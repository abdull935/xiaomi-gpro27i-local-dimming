using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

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
        public DimmingState DesiredModeSdr = DimmingState.Unknown;
        public DimmingState DesiredModeHdr = DimmingState.Unknown;
        public LeftClickAction LeftClick = LeftClickAction.Toggle;

        /// <summary>
        /// Legacy alias for DesiredModeSdr (preserves source/test compatibility).
        /// </summary>
        public DimmingState DesiredMode
        {
            get { return DesiredModeSdr; }
            set { DesiredModeSdr = value; }
        }

        public DimmingState GetDesiredMode(bool isHdr)
        {
            return isHdr ? DesiredModeHdr : DesiredModeSdr;
        }

        public void SetDesiredMode(bool isHdr, DimmingState mode)
        {
            if (isHdr) DesiredModeHdr = mode;
            else DesiredModeSdr = mode;
        }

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
            bool hasSdrKey = false;
            DimmingState legacyDesired = DimmingState.Unknown;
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
                            legacyDesired = ParseMode(vl);
                        else if (k == "desired_mode_sdr")
                        {
                            s.DesiredModeSdr = ParseMode(vl);
                            hasSdrKey = true;
                        }
                        else if (k == "desired_mode_hdr")
                            s.DesiredModeHdr = ParseMode(vl);
                        else if (k == "left_click")
                            s.LeftClick = (vl == "menu") ? LeftClickAction.Menu : LeftClickAction.Toggle;
                    }
                }
            }
            catch { }
            if (!hasSdrKey && legacyDesired != DimmingState.Unknown)
                s.DesiredModeSdr = legacyDesired;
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
                    "desired_mode=" + DesiredModeSdr.ToString().ToLowerInvariant(),
                    "desired_mode_sdr=" + DesiredModeSdr.ToString().ToLowerInvariant(),
                    "desired_mode_hdr=" + DesiredModeHdr.ToString().ToLowerInvariant(),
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

    internal static class StartupTaskHelper
    {
        public const string TaskName = "XiaomiDimmingAutoStart";

        public static string BuildTaskXml(string userId, string executablePath)
        {
            string escUser = SecurityElement.Escape(userId ?? "") ?? "";
            string rawExe = executablePath ?? "";
            if (rawExe.IndexOf(' ') >= 0 && !(rawExe.StartsWith("\"") && rawExe.EndsWith("\"")))
                rawExe = "\"" + rawExe + "\"";
            string escExe = SecurityElement.Escape(rawExe) ?? "";
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <UserId>" + escUser + "</UserId>");
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            sb.AppendLine("      <UserId>" + escUser + "</UserId>");
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>" + escExe + "</Command>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        public static string ExtractCommandFromTaskXml(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            const string openTag = "<Command>";
            const string closeTag = "</Command>";
            int start = xml.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            start += openTag.Length;
            int end = xml.IndexOf(closeTag, start, StringComparison.OrdinalIgnoreCase);
            if (end < start) return null;
            string raw = xml.Substring(start, end - start).Trim();
            return raw
                .Replace("&quot;", "\"")
                .Replace("&apos;", "'")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&amp;", "&");
        }

        private static bool RunSchtasks(string arguments, out string stdout)
        {
            stdout = "";
            try
            {
                string exe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return false;
                    proc.ErrorDataReceived += delegate { };
                    proc.BeginErrorReadLine();
                    stdout = proc.StandardOutput.ReadToEnd();
                    if (!proc.WaitForExit(5000))
                    {
                        try { proc.Kill(); } catch { }
                        return false;
                    }
                    return proc.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TaskExists()
        {
            string unused;
            return RunSchtasks("/Query /TN \"" + TaskName + "\"", out unused);
        }

        public static bool TryGetTaskCommand(out string commandPath)
        {
            commandPath = null;
            string xml;
            if (!RunSchtasks("/Query /TN \"" + TaskName + "\" /XML", out xml))
                return false;
            commandPath = ExtractCommandFromTaskXml(xml);
            return !string.IsNullOrEmpty(commandPath);
        }

        public static bool CreateOrUpdateTask(string userId, string executablePath)
        {
            string tempXml = Path.Combine(Path.GetTempPath(), "XiaomiDimmingTask_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(tempXml, BuildTaskXml(userId, executablePath), Encoding.Unicode);
                string unused;
                return RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tempXml + "\" /F", out unused);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
            }
        }

        public static bool DeleteTask()
        {
            string unused;
            return RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out unused);
        }
    }

    /// <summary>
    /// Detects whether Windows HDR (Advanced Color) is currently active on the connected
    /// Xiaomi G Pro 27i (XMI27B2) / Redmi G Pro 27 (XMIB015) display via standard user32.dll
    /// DisplayConfig APIs (zero kernel drivers, zero external dependencies).
    /// </summary>
    internal static class WindowsHdrDetector
    {
        private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002u;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2u;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9u;
        private const uint ADVANCED_COLOR_ENABLED_BIT = 0x00000002u;

        // Raw EDID bytes 8-11: XMI27B2 = 61 A9 B2 27 -> Mfg=0xA961, Prod=0x27B2
        //                      XMIB015 = 61 A9 15 B0 -> Mfg=0xA961, Prod=0xB015
        internal const ushort EDID_MFG_XMI_LE = 0xA961;
        internal const ushort EDID_MFG_XMI_BE = 0x61A9;
        internal const ushort EDID_PROD_XMI27B2 = 0x27B2;
        internal const ushort EDID_PROD_XMIB015 = 0xB015;

        [StructLayout(LayoutKind.Sequential)]
        internal struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            [MarshalAs(UnmanagedType.Bool)]
            public bool targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
            public ulong pad0;
            public ulong pad1;
            public ulong pad2;
            public ulong pad3;
            public ulong pad4;
            public ulong pad5;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public uint type;
            public uint size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint flags;
            public uint outputTechnology;
            public ushort edidManufactureId;
            public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string monitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value;
            public uint colorEncoding;
            public uint bitsPerColorChannel;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(
            uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME deviceName);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO colorInfo);

        internal static bool IsSupportedMonitorEdid(ushort mfgId, ushort prodId)
        {
            bool mfgMatch = (mfgId == EDID_MFG_XMI_LE || mfgId == EDID_MFG_XMI_BE);
            bool prodMatch = (prodId == EDID_PROD_XMI27B2 || prodId == EDID_PROD_XMIB015);
            return mfgMatch && prodMatch;
        }

        /// <summary>
        /// Returns true if Windows HDR (Advanced Color) is currently enabled on the connected
        /// Xiaomi/Redmi G Pro 27i target (or falls back to any active display if EDID is unavailable).
        /// </summary>
        public static bool IsHdrActiveOnSupportedMonitor()
        {
            try
            {
                uint pathCount, modeCount;
                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out modeCount) != 0)
                    return false;
                if (pathCount == 0 || pathCount > 64)
                    return false;

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[Math.Max(1u, modeCount)];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                    return false;

                bool matchedSupportedTarget = false;
                bool anyHdrActive = false;

                for (int i = 0; i < (int)pathCount; i++)
                {
                    LUID adapterId = paths[i].targetInfo.adapterId;
                    uint targetId = paths[i].targetInfo.id;

                    var colorInfo = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
                    colorInfo.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
                    colorInfo.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO));
                    colorInfo.header.adapterId = adapterId;
                    colorInfo.header.id = targetId;

                    bool targetHdr = false;
                    if (DisplayConfigGetDeviceInfo(ref colorInfo) == 0)
                    {
                        targetHdr = (colorInfo.value & ADVANCED_COLOR_ENABLED_BIT) != 0;
                        if (targetHdr) anyHdrActive = true;
                    }

                    var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                    targetName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    targetName.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_DEVICE_NAME));
                    targetName.header.adapterId = adapterId;
                    targetName.header.id = targetId;

                    if (DisplayConfigGetDeviceInfo(ref targetName) == 0 &&
                        IsSupportedMonitorEdid(targetName.edidManufactureId, targetName.edidProductCodeId))
                    {
                        matchedSupportedTarget = true;
                        if (targetHdr) return true;
                    }
                }

                return matchedSupportedTarget ? false : anyHdrActive;
            }
            catch
            {
                return false;
            }
        }
    }
}
