using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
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
        private readonly ToolStripMenuItem leftClickToggleItem;
        private readonly ToolStripMenuItem leftClickMenuItem;
        private readonly ToolStripMenuItem enforceItem;
        private readonly ToolStripMenuItem themeToggleItem;
        private readonly ToolStripMenuItem notifyItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly ToolStripMenuItem refreshItem;
        private readonly ToolStripMenuItem copyDiagItem;
        private readonly ToolStripMenuItem exitItem;
        private readonly Dictionary<string, ToolStripMenuItem> hotkeyMenuItems = new Dictionary<string, ToolStripMenuItem>();

        private readonly Icon iconHigh;
        private readonly Icon iconMed;
        private readonly Icon iconOff;
        private readonly Icon iconBusy;
        private readonly Icon iconUnknown;

        private readonly AppSettings settings;
        private readonly ManualResetEventSlim workerIdleEvent = new ManualResetEventSlim(true);
        private readonly Stopwatch leftClickDebounceSw = Stopwatch.StartNew();
        private long lastLeftClickMs = -10000;

        // Single-slot latest-wins pending queue when busy (fixes L2)
        private readonly object pendingLock = new object();
        private bool hasPending = false;
        private WorkerAction pendingAction = WorkerAction.Status;
        private DimmingState pendingTarget = DimmingState.Unknown;
        private bool pendingAllowEnforce = false;

        private DimmingState currentState = DimmingState.Unknown;
        private string currentVendor = "";
        private string currentConnector = "";
        private string lastErrorShort = "";
        private OperationResult lastResult = null;
        private DimmingSnapshot lastSnapshot = null;
        private FirmwareGateResult lastGate = null;
        private DateTime lastRefreshUtc = DateTime.MinValue;
        private bool wasMonitorMissing = false;
        private bool safetyBalloonShownThisSession = false;
        private bool hotkeyConflict = false;
        private int busyFlag = 0;
        private volatile bool isDisposing = false;
        private bool exitRequested = false;

        public TrayApplicationContext()
        {
            uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            settings = AppSettings.Load();
            ValidateHotkeySetting();
            EnsureStartupPathUpToDate();

            XiaomiMonitorController.SetAllowUnknownFirmware(settings.AllowUnknownFirmware);
            XiaomiMonitorController.Log.Info(string.Format(
                "Tray app starting (hotkey={0}, enforce={1}, left_click={2}, allow_unknown_firmware={3}).",
                settings.HotkeyId, settings.EnforceMode, settings.LeftClick, settings.AllowUnknownFirmware));

            menuFont = new Font("Segoe UI", 9.2f);
            boldFont = new Font("Segoe UI Semibold", 9.2f);

            iconHigh    = IconFactory.CreateStatusIcon(Color.FromArgb(255, 195, 40),  Color.FromArgb(255, 248, 220), true,  false);
            iconMed     = IconFactory.CreateStatusIcon(Color.FromArgb(235, 155, 45),  Color.FromArgb(255, 238, 200), true,  true);
            iconOff     = IconFactory.CreateStatusIcon(Color.FromArgb(148, 158, 174), Color.FromArgb(88, 96, 112),   false, false);
            iconBusy    = IconFactory.CreateStatusIcon(Color.FromArgb(75, 180, 255),  Color.FromArgb(225, 244, 255), true,  false);
            iconUnknown = IconFactory.CreateStatusIcon(Color.FromArgb(220, 95, 95),   Color.FromArgb(140, 60, 60),   false, false);

            menu = new ContextMenuStrip { Font = menuFont };
            menu.Opening += OnMenuOpening;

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

            var leftClickParent = new ToolStripMenuItem("Left-Click Action");
            leftClickToggleItem = new ToolStripMenuItem("Toggle Local Dimming", null, (s, e) => SetLeftClickAction(LeftClickAction.Toggle));
            leftClickMenuItem   = new ToolStripMenuItem("Open Menu",            null, (s, e) => SetLeftClickAction(LeftClickAction.Menu));
            leftClickParent.DropDownItems.AddRange(new ToolStripItem[] { leftClickToggleItem, leftClickMenuItem });

            var hotkeyParent = new ToolStripMenuItem("Global Hotkey");
            foreach (var p in Presets)
            {
                var preset = p;
                var mi = new ToolStripMenuItem(preset.Label, null, (s, e) => SelectHotkey(preset.Id));
                hotkeyMenuItems[preset.Id] = mi;
                hotkeyParent.DropDownItems.Add(mi);
            }

            enforceItem = new ToolStripMenuItem("Enforce Chosen Mode (after wake/HDR)", null, (s, e) =>
            {
                settings.EnforceMode = !settings.EnforceMode;
                if (settings.EnforceMode && settings.DesiredMode == DimmingState.Unknown && currentState != DimmingState.Unknown)
                    settings.DesiredMode = currentState;
                settings.Save();
                XiaomiMonitorController.Log.Info("EnforceMode toggled to " + settings.EnforceMode + " (desired=" + settings.DesiredMode + ").");
                SyncUi();
            });

            themeToggleItem = new ToolStripMenuItem("Light Theme", null, (s, e) => ToggleTheme());

            notifyItem = new ToolStripMenuItem("Show Popups", null, (s, e) =>
            {
                settings.ShowNotifications = !settings.ShowNotifications;
                settings.Save();
                SyncUi();
            });

            startupItem  = new ToolStripMenuItem("Start with Windows", null, (s, e) => ToggleStartup());
            refreshItem  = new ToolStripMenuItem("Refresh Status", null, (s, e) => TriggerRefresh(false));
            copyDiagItem = new ToolStripMenuItem("Copy Diagnostics", null, (s, e) => CopyDiagnosticsToClipboard());
            exitItem     = new ToolStripMenuItem("Exit", null, (s, e) => RequestGracefulExit());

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
            menu.Items.Add(leftClickParent);
            menu.Items.Add(enforceItem);
            menu.Items.Add(themeToggleItem);
            menu.Items.Add(notifyItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(refreshItem);
            menu.Items.Add(copyDiagItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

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
            msgWindow.ExternalRefreshRequested += () => TriggerRefresh(false);

            ApplyMenuTheme();
            ApplyHotkey(settings.HotkeyId);
            SyncUi();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            TriggerRefresh(false);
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
            XiaomiMonitorController.Log.Warn(string.Format(
                "Configured hotkey '{0}' was removed or is unsupported; falling back to '{1}'.",
                settings.HotkeyId, AppSettings.DefaultHotkeyId));
            settings.HotkeyId = AppSettings.DefaultHotkeyId;
            settings.Save();
        }

        private void EnsureStartupPathUpToDate()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                {
                    if (key == null) return;
                    string existing = key.GetValue(RUN_VALUE_NAME) as string;
                    if (string.IsNullOrEmpty(existing)) return;

                    string expected = "\"" + Application.ExecutablePath + "\"";
                    if (!string.Equals(existing, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue(RUN_VALUE_NAME, expected);
                        XiaomiMonitorController.Log.Info("Updated Start-with-Windows registry path after executable move.");
                    }
                }
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Warn("Could not verify startup registry path: " + ex.Message);
            }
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

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (isDisposing) return;
            bool stale = (DateTime.UtcNow - lastRefreshUtc).TotalSeconds > MENU_REFRESH_STALE_SEC;
            bool busy = (Interlocked.CompareExchange(ref busyFlag, 0, 0) != 0);
            if (stale && !busy)
            {
                TriggerRefresh(false);
            }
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
                sb.AppendLine("Enforce Mode: " + settings.EnforceMode + " (Desired=" + settings.DesiredMode + ")");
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

        private void TriggerRefresh(bool allowEnforceOnMismatch)
        {
            RunWorkerAsync(WorkerAction.Status, DimmingState.Unknown, allowEnforceOnMismatch);
        }

        private void TriggerToggle()
        {
            RunWorkerAsync(WorkerAction.Toggle, settings.ToggleTarget, false);
        }

        private void TriggerSetMode(DimmingState mode)
        {
            RunWorkerAsync(WorkerAction.SetMode, mode, false);
        }

        private void RunWorkerAsync(WorkerAction action, DimmingState targetMode, bool allowEnforceOnMismatch)
        {
            if (isDisposing) return;

            if (Interlocked.CompareExchange(ref busyFlag, 1, 0) != 0)
            {
                // Queue one pending request (latest wins) so inputs and display-change refreshes are never lost
                lock (pendingLock)
                {
                    hasPending = true;
                    pendingAction = action;
                    pendingTarget = targetMode;
                    pendingAllowEnforce = pendingAllowEnforce || allowEnforceOnMismatch;
                }
                return;
            }

            workerIdleEvent.Reset();
            SyncUi();

            var t = new Thread(delegate()
            {
                OperationResult res = null;
                try
                {
                    if (action == WorkerAction.Toggle) res = XiaomiMonitorController.ToggleResult(targetMode);
                    else if (action == WorkerAction.SetMode) res = XiaomiMonitorController.SetModeResult(targetMode);
                    else res = XiaomiMonitorController.GetStatusResult();
                }
                catch (Exception ex)
                {
                    res = OperationResult.FromException(ex, currentVendor, currentConnector, lastGate, new OpStats());
                }
                finally
                {
                    Interlocked.Exchange(ref busyFlag, 0);
                    workerIdleEvent.Set();

                    if (!isDisposing)
                    {
                        uiSync.Post(_ => OnOperationCompleted(action, res, allowEnforceOnMismatch), null);
                    }
                }
            });
            t.IsBackground = false;
            t.Name = "XiaomiDdcWorker";
            t.Start();
        }

        private void OnOperationCompleted(WorkerAction action, OperationResult res, bool allowEnforceOnMismatch)
        {
            if (isDisposing || res == null) return;

            lastResult = res;
            if (res.GateResult != null) lastGate = res.GateResult;
            if (!string.IsNullOrEmpty(res.GpuVendor)) currentVendor = res.GpuVendor;
            if (!string.IsNullOrEmpty(res.Connector)) currentConnector = res.Connector;

            bool triggerOneShotEnforce = false;

            if (res.Success)
            {
                bool monitorReappeared = wasMonitorMissing;
                wasMonitorMissing = false;
                lastErrorShort = "";
                lastSnapshot = res.Snapshot;
                currentState = res.State;
                lastRefreshUtc = DateTime.UtcNow;

                if (action == WorkerAction.Toggle || action == WorkerAction.SetMode)
                {
                    if (res.State != DimmingState.Unknown)
                    {
                        settings.DesiredMode = res.State;
                        settings.Save();
                    }
                }
                else if (action == WorkerAction.Status)
                {
                    if (settings.EnforceMode &&
                        (allowEnforceOnMismatch || monitorReappeared) &&
                        settings.DesiredMode != DimmingState.Unknown &&
                        res.State != settings.DesiredMode)
                    {
                        triggerOneShotEnforce = true;
                        XiaomiMonitorController.Log.Info(string.Format(
                            "Enforce mode: measured {0} differs from desired {1} after event; re-applying once.",
                            res.State, settings.DesiredMode));
                    }
                }

                SyncUi();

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

                lastErrorShort = string.IsNullOrEmpty(res.ShortReason) ? "Operation failed" : res.ShortReason;
                if (res.Snapshot != null) lastSnapshot = res.Snapshot;
                currentState = res.Snapshot != null ? res.Snapshot.State : DimmingState.Unknown;
                SyncUi();

                if (res.IsSafetyAbort && !safetyBalloonShownThisSession)
                {
                    safetyBalloonShownThisSession = true;
                    trayIcon.ShowBalloonTip(
                        4000,
                        "Xiaomi G Pro 27i \u2014 Safety Notice",
                        lastErrorShort + ". Right-click -> Copy Diagnostics for details.",
                        ToolTipIcon.Warning);
                }
            }

            // Drain any queued request (user input takes priority over one-shot enforce)
            WorkerAction nextAction = WorkerAction.Status;
            DimmingState nextTarget = DimmingState.Unknown;
            bool nextEnforce = false;
            bool runNext = false;

            lock (pendingLock)
            {
                if (hasPending)
                {
                    hasPending = false;
                    nextAction = pendingAction;
                    nextTarget = pendingTarget;
                    nextEnforce = pendingAllowEnforce;
                    pendingAllowEnforce = false;
                    runNext = true;
                }
            }

            if (runNext)
            {
                RunWorkerAsync(nextAction, nextTarget, nextEnforce);
            }
            else if (triggerOneShotEnforce)
            {
                // allowEnforceOnMismatch = false prevents any possibility of a loop
                RunWorkerAsync(WorkerAction.SetMode, settings.DesiredMode, false);
            }
        }

        private void SyncUi()
        {
            if (isDisposing) return;

            bool busy = (Interlocked.CompareExchange(ref busyFlag, 0, 0) != 0);
            var preset = GetPreset(settings.HotkeyId);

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
            string connText = string.IsNullOrEmpty(currentVendor) ? "" : (" (" + currentConnector + " \u00B7 " + currentVendor + ")");
            string targetLabel = settings.ToggleTarget == DimmingState.Medium ? "Medium" : "High";

            FirmwareGateResult g = lastGate ?? XiaomiMonitorController.LastGateResult;
            bool unverifiedOverride = (g != null && g.UsedUnverifiedOverride);

            if (!string.IsNullOrEmpty(lastErrorShort))
            {
                statusItem.Text = "Error: " + lastErrorShort;
            }
            else if (unverifiedOverride)
            {
                statusItem.Text = "\u26A0 Unverified firmware \u00B7 " + stateText + connText;
            }
            else
            {
                statusItem.Text = "Local Dimming: " + stateText + connText;
            }

            string shortHk = preset.Id == "CtrlAltL" ? "Ctrl + Alt + L"
                           : (preset.Id == "CtrlAltD" ? "Ctrl + Alt + D" : preset.Label);
            string hkSuffix = preset.Key == Keys.None ? ""
                            : (hotkeyConflict ? ("   [" + shortHk + " in use]") : ("   " + shortHk));
            toggleItem.Text = "Toggle (Off \u2194 " + targetLabel + ")" + hkSuffix;

            highItem.Checked = (currentState == DimmingState.High);
            medItem.Checked  = (currentState == DimmingState.Medium);
            lowItem.Checked  = (currentState == DimmingState.Low);
            offItem.Checked  = (currentState == DimmingState.Off);

            targetHighItem.Checked = (settings.ToggleTarget != DimmingState.Medium);
            targetMedItem.Checked  = (settings.ToggleTarget == DimmingState.Medium);

            leftClickToggleItem.Checked = (settings.LeftClick != LeftClickAction.Menu);
            leftClickMenuItem.Checked   = (settings.LeftClick == LeftClickAction.Menu);

            foreach (var kv in hotkeyMenuItems)
                kv.Value.Checked = string.Equals(kv.Key, preset.Id, StringComparison.OrdinalIgnoreCase);

            enforceItem.Checked = settings.EnforceMode;

            themeToggleItem.Text = (settings.Theme == ThemeMode.Dark)
                ? "\u2600 Switch to Light Theme"
                : "\u263E Switch to Dark Theme";

            notifyItem.Checked = settings.ShowNotifications;
            startupItem.Checked = IsStartupEnabled();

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
        }

        private void RequestGracefulExit()
        {
            if (exitRequested) return;
            exitRequested = true;
            isDisposing = true;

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

                var sw = Stopwatch.StartNew();
                while (!workerIdleEvent.IsSet && sw.ElapsedMilliseconds < SAFE_EXIT_WAIT_MS)
                {
                    Application.DoEvents();
                    workerIdleEvent.Wait(50);
                }
                if (!workerIdleEvent.IsSet)
                    XiaomiMonitorController.Log.Warn("Timed out waiting for in-flight operation during exit.");
            }

            ExitThread();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !isDisposing)
            {
                Task.Run(() =>
                {
                    XiaomiMonitorController.InvalidateSession("PowerModes.Resume");
                    Thread.Sleep(2500);
                    if (!isDisposing) uiSync.Post(_ => TriggerRefresh(true), null);
                });
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (!isDisposing)
            {
                Task.Run(() =>
                {
                    XiaomiMonitorController.InvalidateSession("DisplaySettingsChanged");
                    Thread.Sleep(1500);
                    if (!isDisposing) uiSync.Post(_ => TriggerRefresh(true), null);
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
            workerIdleEvent.Dispose();
            XiaomiMonitorController.Shutdown();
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
            if (args != null && args.Length > 0)
            {
                string cmd = args[0].Trim().ToLowerInvariant();
                if (cmd != "--tray" && cmd != "-tray" && cmd != "/tray" && cmd != "--minimized")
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
