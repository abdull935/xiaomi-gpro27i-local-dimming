using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace XiaomiDimming
{
    internal static class DdcMutexFactory
    {
        /// <summary>
        /// Opens or creates a named mutex accessible to both standard and UAC-elevated tokens
        /// of the current Windows user (plus Builtin Administrators), preventing UnauthorizedAccessException
        /// when a standard CLI runs alongside an elevated Intel tray while keeping Local\ mutex names
        /// compatible with sibling DDC utilities and blocking other local users.
        /// </summary>
        public static Mutex OpenOrCreateCurrentUserMutex(string name, bool initiallyOwned, out bool createdNew)
        {
            MutexSecurity sec = null;
            try
            {
                sec = new MutexSecurity();
                sec.SetAccessRuleProtection(true, false);
                using (var id = WindowsIdentity.GetCurrent())
                {
                    if (id != null && id.User != null)
                    {
                        sec.AddAccessRule(new MutexAccessRule(
                            id.User,
                            MutexRights.Synchronize | MutexRights.Modify,
                            AccessControlType.Allow));
                    }
                }
                sec.AddAccessRule(new MutexAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    MutexRights.FullControl,
                    AccessControlType.Allow));
            }
            catch
            {
                sec = null;
            }

            try
            {
                if (sec != null)
                    return new Mutex(initiallyOwned, name, out createdNew, sec);
                return new Mutex(initiallyOwned, name, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                createdNew = false;
                return Mutex.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify);
            }
        }
    }

    internal interface IDdcSession : IDisposable
    {
        string GpuVendor { get; }
        string Connector { get; }
        string EdidModel { get; }
        bool WriteDdcPayload(byte[] payload);
        bool ReadDdcRaw(byte[] recvBuf);
    }

    internal static class NativeDllLoader
    {
        // Restricts DLL resolution strictly to C:\Windows\System32 to prevent DLL search-order hijacking.
        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        public static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FreeLibrary(IntPtr hModule);

        public static IntPtr LoadSystemLibrary(string dllName)
        {
            return LoadLibraryEx(dllName, IntPtr.Zero, LOAD_LIBRARY_SEARCH_SYSTEM32);
        }
    }

    /// <summary>
    /// Temporarily redirects native stdout (both Win32 STD_OUTPUT_HANDLE and C runtime fd 1 on
    /// ucrtbase.dll / msvcrt.dll) to NUL around noisy third-party driver calls (such as early
    /// OEM ControlLib.dll 1.0.10 debug printf output) so CLI --json stays clean and valid.
    /// </summary>
    internal static class NativeStdoutSuppressor
    {
        private const int STD_OUTPUT_HANDLE = -11;
        private const uint GENERIC_WRITE = 0x40000000u;
        private const uint FILE_SHARE_READ = 0x00000001u;
        private const uint FILE_SHARE_WRITE = 0x00000002u;
        private const uint OPEN_EXISTING = 3u;
        private const int O_WRONLY = 1;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnDup(int fd);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnDup2(int fd1, int fd2);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnClose(int fd);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private delegate int PfnOpen(string filename, int oflag, int pmode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnFflush(IntPtr stream);

        private sealed class CrtBinding
        {
            public PfnDup Dup;
            public PfnDup2 Dup2;
            public PfnClose Close;
            public PfnOpen Open;
            public PfnFflush Fflush;
        }

        private static readonly object SyncLock = new object();
        private static bool s_crtsLoaded = false;
        private static CrtBinding[] s_crts = new CrtBinding[0];
        private static IntPtr s_persistentNullHandle = IntPtr.Zero;

        /// <summary>
        /// Loads a System32 DLL while Win32 STD_OUTPUT_HANDLE points to a process-lifetime NUL handle.
        /// This ensures statically linked (/MT) driver DLLs such as OEM ControlLib.dll 1.0.10 bind
        /// their private CRT stdout to NUL at DllMain time without affecting the host app's Console.Out.
        /// </summary>
        public static IntPtr LoadSystemLibraryWithNullStdOut(string dllName)
        {
            lock (SyncLock)
            {
                try { Console.Out.Flush(); } catch { }
                IntPtr origStdOut = IntPtr.Zero;
                bool redirected = false;
                try
                {
                    if (s_persistentNullHandle == IntPtr.Zero || s_persistentNullHandle == INVALID_HANDLE_VALUE)
                    {
                        s_persistentNullHandle = CreateFile("NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                            IntPtr.Zero, OPEN_EXISTING, 0u, IntPtr.Zero);
                    }
                    if (s_persistentNullHandle != IntPtr.Zero && s_persistentNullHandle != INVALID_HANDLE_VALUE)
                    {
                        origStdOut = GetStdHandle(STD_OUTPUT_HANDLE);
                        if (SetStdHandle(STD_OUTPUT_HANDLE, s_persistentNullHandle))
                            redirected = true;
                    }
                    return NativeDllLoader.LoadSystemLibrary(dllName);
                }
                finally
                {
                    if (redirected)
                    {
                        try { SetStdHandle(STD_OUTPUT_HANDLE, origStdOut); } catch { }
                    }
                }
            }
        }

        private static CrtBinding TryLoadCrt(string dllName)
        {
            IntPtr h = NativeDllLoader.LoadSystemLibrary(dllName);
            if (h == IntPtr.Zero) return null;
            IntPtr pDup = NativeDllLoader.GetProcAddress(h, "_dup");
            IntPtr pDup2 = NativeDllLoader.GetProcAddress(h, "_dup2");
            IntPtr pClose = NativeDllLoader.GetProcAddress(h, "_close");
            IntPtr pOpen = NativeDllLoader.GetProcAddress(h, "_open");
            IntPtr pFlush = NativeDllLoader.GetProcAddress(h, "fflush");
            if (pDup == IntPtr.Zero || pDup2 == IntPtr.Zero || pClose == IntPtr.Zero ||
                pOpen == IntPtr.Zero || pFlush == IntPtr.Zero)
            {
                NativeDllLoader.FreeLibrary(h);
                return null;
            }
            return new CrtBinding
            {
                Dup = (PfnDup)Marshal.GetDelegateForFunctionPointer(pDup, typeof(PfnDup)),
                Dup2 = (PfnDup2)Marshal.GetDelegateForFunctionPointer(pDup2, typeof(PfnDup2)),
                Close = (PfnClose)Marshal.GetDelegateForFunctionPointer(pClose, typeof(PfnClose)),
                Open = (PfnOpen)Marshal.GetDelegateForFunctionPointer(pOpen, typeof(PfnOpen)),
                Fflush = (PfnFflush)Marshal.GetDelegateForFunctionPointer(pFlush, typeof(PfnFflush))
            };
        }

        private static CrtBinding[] GetCrtsLocked()
        {
            if (!s_crtsLoaded)
            {
                s_crtsLoaded = true;
                var list = new List<CrtBinding>(2);
                CrtBinding ucrt = TryLoadCrt("ucrtbase.dll");
                if (ucrt != null) list.Add(ucrt);
                CrtBinding msvcrt = TryLoadCrt("msvcrt.dll");
                if (msvcrt != null) list.Add(msvcrt);
                s_crts = list.ToArray();
            }
            return s_crts;
        }

        public static T Run<T>(Func<T> action)
        {
            lock (SyncLock)
            {
                try { Console.Out.Flush(); } catch { }

                IntPtr origStdOut = IntPtr.Zero;
                IntPtr hNull = INVALID_HANDLE_VALUE;
                bool win32Redirected = false;

                CrtBinding[] crts = GetCrtsLocked();
                int[] savedFds = new int[crts.Length];
                for (int i = 0; i < savedFds.Length; i++) savedFds[i] = -1;

                try
                {
                    // Capture real Win32 STD_OUTPUT_HANDLE BEFORE CRT _dup2 mutates it (#14).
                    try { origStdOut = GetStdHandle(STD_OUTPUT_HANDLE); } catch { }

                    // 1. Redirect CRT fd 1 (ucrtbase.dll & msvcrt.dll) to NUL
                    for (int i = 0; i < crts.Length; i++)
                    {
                        try
                        {
                            crts[i].Fflush(IntPtr.Zero);
                            int dupFd = crts[i].Dup(1);
                            if (dupFd >= 0)
                            {
                                int nullFd = crts[i].Open("NUL", O_WRONLY, 0);
                                if (nullFd >= 0)
                                {
                                    if (crts[i].Dup2(nullFd, 1) == 0)
                                        savedFds[i] = dupFd;
                                    else
                                        crts[i].Close(dupFd);
                                    crts[i].Close(nullFd);
                                }
                                else
                                {
                                    crts[i].Close(dupFd);
                                }
                            }
                        }
                        catch { }
                    }

                    // 2. Redirect Win32 STD_OUTPUT_HANDLE to NUL
                    try
                    {
                        hNull = CreateFile("NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                            IntPtr.Zero, OPEN_EXISTING, 0u, IntPtr.Zero);
                        if (hNull != INVALID_HANDLE_VALUE && hNull != IntPtr.Zero)
                        {
                            if (SetStdHandle(STD_OUTPUT_HANDLE, hNull))
                                win32Redirected = true;
                        }
                    }
                    catch { }

                    return action();
                }
                finally
                {
                    // Flush any buffered native output into NUL before restoring handles
                    for (int i = crts.Length - 1; i >= 0; i--)
                    {
                        try { crts[i].Fflush(IntPtr.Zero); } catch { }
                    }

                    for (int i = crts.Length - 1; i >= 0; i--)
                    {
                        if (savedFds[i] >= 0)
                        {
                            try
                            {
                                crts[i].Dup2(savedFds[i], 1);
                                crts[i].Close(savedFds[i]);
                            }
                            catch { }
                        }
                    }

                    if (win32Redirected)
                    {
                        try { SetStdHandle(STD_OUTPUT_HANDLE, origStdOut); } catch { }
                    }
                    if (hNull != INVALID_HANDLE_VALUE && hNull != IntPtr.Zero)
                    {
                        try { CloseHandle(hNull); } catch { }
                    }
                }
            }
        }
    }

    internal static class EdidVerifier
    {
        public static bool HasValidEdidHeader(byte[] edid)
        {
            return edid != null && edid.Length >= 128 &&
                   edid[0] == 0x00 && edid[1] == 0xFF && edid[2] == 0xFF && edid[3] == 0xFF &&
                   edid[4] == 0xFF && edid[5] == 0xFF && edid[6] == 0xFF && edid[7] == 0x00;
        }

        /// <summary>
        /// Decodes the 7-character VESA EDID PNP ID (e.g., "XMI27B2", "XMIB015") for diagnostics.
        /// </summary>
        public static string FormatPnpId(byte[] edid)
        {
            if (!HasValidEdidHeader(edid)) return null;
            ushort mfg = (ushort)((edid[8] << 8) | edid[9]);
            int a = (mfg >> 10) & 0x1F;
            int b = (mfg >> 5) & 0x1F;
            int c = mfg & 0x1F;
            if (a < 1 || a > 26 || b < 1 || b > 26 || c < 1 || c > 26) return null;
            ushort prod = (ushort)(edid[10] | (edid[11] << 8));
            return string.Format("{0}{1}{2}{3:X4}", (char)('@' + a), (char)('@' + b), (char)('@' + c), prod);
        }

        /// <summary>
        /// Strictly matches supported Xiaomi/Redmi G Pro 27i EDIDs:
        ///   - XMI27B2: 00 FF FF FF FF FF FF 00 61 A9 B2 27 (Xiaomi G Pro 27i Global)
        ///   - XMIB015: 00 FF FF FF FF FF FF 00 61 A9 15 B0 (Redmi G Pro 27 CN — verified on 1.0.12 / 1.0.19)
        /// </summary>
        public static string MatchSupportedModel(byte[] edid)
        {
            if (!HasValidEdidHeader(edid)) return null;
            if (edid[8] != 0x61 || edid[9] != 0xA9) return null; // "XMI"
            if (edid[10] == 0xB2 && edid[11] == 0x27) return "XMI27B2";
            if (edid[10] == 0x15 && edid[11] == 0xB0) return "XMIB015";
            return null;
        }

        public static bool IsXiaomiGPro27i(byte[] edid)
        {
            return MatchSupportedModel(edid) != null;
        }
    }

    // =========================================================================
    // AMD Radeon Backend (System32\atiadlxx.dll - ADL_Display_DDCBlockAccess_Get)
    // =========================================================================
    internal sealed class AmdAdlSession : IDdcSession
    {
        private const int ADL_OK = 0;
        private const int ADL_MAX_DISPLAY_NAME = 256;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ADL_MAIN_MALLOC_CALLBACK(int iSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLDisplayID
        {
            public int iDisplayLogicalIndex;
            public int iDisplayPhysicalIndex;
            public int iDisplayLogicalAdapterIndex;
            public int iDisplayPhysicalAdapterIndex;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct ADLDisplayInfo
        {
            public ADLDisplayID displayID;
            public int iDisplayControllerIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_DISPLAY_NAME)]
            public string strDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_DISPLAY_NAME)]
            public string strDisplayManufacturerName;
            public int iDisplayType;
            public int iDisplayOutputType;
            public int iDisplayConnector;
            public int iDisplayInfoMask;
            public int iDisplayInfoValue;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct ADLDisplayEDIDData
        {
            public int iSize;
            public int iFlag;
            public int iEDIDSize;
            public int iBlockIndex;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public byte[] cEDIDData;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public int[] iReserved;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlMainControlCreate(ADL_MAIN_MALLOC_CALLBACK cb, int enumConnected);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlMainControlDestroy();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlAdapterNumberOfAdaptersGet(out int numAdapters);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlAdapterActiveGet(int adapterIdx, out int status);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlDisplayInfoGet(int adapterIdx, out int numDisp, out IntPtr pInfo, int forceDetect);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlDisplayEdidDataGet(int adapterIdx, int dispIdx, ref ADLDisplayEDIDData edidData);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnAdlDdcBlockAccessGet(
            int adapterIdx, int dispIdx, int option, int cmdIdx,
            int sendLen, byte[] sendBuf, ref int recvLen, byte[] recvBuf);

        private IntPtr hDll;
        private PfnAdlMainControlDestroy fnDestroy;
        private PfnAdlDdcBlockAccessGet fnDdcAccess;
        private readonly List<IntPtr> allocated = new List<IntPtr>();
        private readonly ADL_MAIN_MALLOC_CALLBACK mallocCb;
        private int adapterIdx;
        private int dispIdx;
        private bool adlCreated;

        public string GpuVendor { get { return "AMD"; } }
        public string Connector { get; private set; }
        public string EdidModel { get; private set; }

        private AmdAdlSession()
        {
            mallocCb = Allocate;
        }

        private IntPtr Allocate(int size)
        {
            IntPtr p = Marshal.AllocHGlobal(size);
            allocated.Add(p);
            return p;
        }

        public static AmdAdlSession TryOpen(out string diagnostic)
        {
            diagnostic = null;
            IntPtr h = NativeDllLoader.LoadSystemLibrary("atiadlxx.dll");
            if (h == IntPtr.Zero)
            {
                diagnostic = "AMD ADL (System32\\atiadlxx.dll) not installed.";
                return null;
            }

            var s = new AmdAdlSession { hDll = h };
            try
            {
                IntPtr pCreate = NativeDllLoader.GetProcAddress(h, "ADL_Main_Control_Create");
                IntPtr pDestroy = NativeDllLoader.GetProcAddress(h, "ADL_Main_Control_Destroy");
                IntPtr pNumAdp = NativeDllLoader.GetProcAddress(h, "ADL_Adapter_NumberOfAdapters_Get");
                IntPtr pActive = NativeDllLoader.GetProcAddress(h, "ADL_Adapter_Active_Get");
                IntPtr pDispInfo = NativeDllLoader.GetProcAddress(h, "ADL_Display_DisplayInfo_Get");
                IntPtr pEdid = NativeDllLoader.GetProcAddress(h, "ADL_Display_EdidData_Get");
                IntPtr pDdc = NativeDllLoader.GetProcAddress(h, "ADL_Display_DDCBlockAccess_Get");

                if (pCreate == IntPtr.Zero || pDestroy == IntPtr.Zero || pDispInfo == IntPtr.Zero || pEdid == IntPtr.Zero || pDdc == IntPtr.Zero)
                {
                    diagnostic = "AMD ADL exports incomplete.";
                    s.Dispose();
                    return null;
                }

                var fnCreate = (PfnAdlMainControlCreate)Marshal.GetDelegateForFunctionPointer(pCreate, typeof(PfnAdlMainControlCreate));
                s.fnDestroy = (PfnAdlMainControlDestroy)Marshal.GetDelegateForFunctionPointer(pDestroy, typeof(PfnAdlMainControlDestroy));
                var fnNumAdp = pNumAdp != IntPtr.Zero ? (PfnAdlAdapterNumberOfAdaptersGet)Marshal.GetDelegateForFunctionPointer(pNumAdp, typeof(PfnAdlAdapterNumberOfAdaptersGet)) : null;
                var fnActive = pActive != IntPtr.Zero ? (PfnAdlAdapterActiveGet)Marshal.GetDelegateForFunctionPointer(pActive, typeof(PfnAdlAdapterActiveGet)) : null;
                var fnDispInfo = (PfnAdlDisplayInfoGet)Marshal.GetDelegateForFunctionPointer(pDispInfo, typeof(PfnAdlDisplayInfoGet));
                var fnEdid = (PfnAdlDisplayEdidDataGet)Marshal.GetDelegateForFunctionPointer(pEdid, typeof(PfnAdlDisplayEdidDataGet));
                s.fnDdcAccess = (PfnAdlDdcBlockAccessGet)Marshal.GetDelegateForFunctionPointer(pDdc, typeof(PfnAdlDdcBlockAccessGet));

                if (fnCreate(s.mallocCb, 1) != ADL_OK)
                {
                    diagnostic = "AMD ADL_Main_Control_Create failed.";
                    s.Dispose();
                    return null;
                }
                s.adlCreated = true;

                int numAdapters = 1;
                if (fnNumAdp != null)
                {
                    int n;
                    if (fnNumAdp(out n) == ADL_OK && n > 0) numAdapters = n;
                }

                int dSize = Marshal.SizeOf(typeof(ADLDisplayInfo));
                int edidStructSize = Marshal.SizeOf(typeof(ADLDisplayEDIDData));
                var seenEdids = new List<string>();

                for (int a = 0; a < numAdapters; a++)
                {
                    if (fnActive != null)
                    {
                        int active;
                        if (fnActive(a, out active) != ADL_OK || active == 0) continue;
                    }

                    int numDisp = 0;
                    IntPtr pDisp = IntPtr.Zero;
                    if (fnDispInfo(a, out numDisp, out pDisp, 0) != ADL_OK || pDisp == IntPtr.Zero)
                        continue;

                    for (int d = 0; d < numDisp; d++)
                    {
                        var di = (ADLDisplayInfo)Marshal.PtrToStructure(IntPtr.Add(pDisp, d * dSize), typeof(ADLDisplayInfo));
                        if ((di.iDisplayInfoMask & 1) == 0 || (di.iDisplayInfoValue & 1) == 0) continue;

                        var edid = new ADLDisplayEDIDData
                        {
                            iSize = edidStructSize,
                            iFlag = 0,
                            iEDIDSize = 0,
                            iBlockIndex = 0,
                            cEDIDData = new byte[256],
                            iReserved = new int[4]
                        };

                        if (fnEdid(a, di.displayID.iDisplayLogicalIndex, ref edid) == ADL_OK)
                        {
                            string matched = EdidVerifier.MatchSupportedModel(edid.cEDIDData);
                            if (matched != null)
                            {
                                s.adapterIdx = a;
                                s.dispIdx = di.displayID.iDisplayLogicalIndex;
                                s.EdidModel = matched;
                                s.Connector = di.iDisplayConnector == 15 ? "DisplayPort"
                                            : (di.iDisplayConnector == 10 ? "HDMI" : ("Port " + di.iDisplayConnector));
                                return s;
                            }
                            string pnp = EdidVerifier.FormatPnpId(edid.cEDIDData);
                            if (pnp != null && !seenEdids.Contains(pnp)) seenEdids.Add(pnp);
                        }
                    }
                }

                string seenSuffix = seenEdids.Count > 0 ? (" Active EDIDs: " + string.Join(", ", seenEdids.ToArray()) + ".") : "";
                diagnostic = "AMD ADL active, but Xiaomi/Redmi G Pro 27i (XMI27B2 / XMIB015) not found on AMD outputs." + seenSuffix;
                s.Dispose();
                return null;
            }
            catch (Exception ex)
            {
                diagnostic = "AMD ADL error: " + ex.Message;
                s.Dispose();
                return null;
            }
        }

        public bool WriteDdcPayload(byte[] payload)
        {
            DdcCommandPolicy.CheckI2cAddress(DdcFrames.DDC_WRITE_ADDR);
            DdcCommandPolicy.CheckPayload(payload);
            byte[] pkt = DdcFrames.BuildWriteFrame(payload);
            byte[] dummy = new byte[1];
            int zero = 0;
            return fnDdcAccess(adapterIdx, dispIdx, 0, 0, pkt.Length, pkt, ref zero, dummy) == ADL_OK;
        }

        public bool ReadDdcRaw(byte[] recvBuf)
        {
            DdcCommandPolicy.CheckI2cAddress(DdcFrames.DDC_READ_ADDR);
            byte[] readCmd = new byte[] { DdcFrames.DDC_READ_ADDR };
            int rLen = recvBuf.Length;
            return fnDdcAccess(adapterIdx, dispIdx, 0, 0, 1, readCmd, ref rLen, recvBuf) == ADL_OK && rLen > 0;
        }

        public void Dispose()
        {
            if (adlCreated && fnDestroy != null)
            {
                try { fnDestroy(); } catch { }
                adlCreated = false;
            }
            for (int i = 0; i < allocated.Count; i++)
            {
                if (allocated[i] != IntPtr.Zero) Marshal.FreeHGlobal(allocated[i]);
            }
            allocated.Clear();
            if (hDll != IntPtr.Zero)
            {
                NativeDllLoader.FreeLibrary(hDll);
                hDll = IntPtr.Zero;
            }
        }
    }

    // =========================================================================
    // Testable NVAPI Read-Address Latching Helper (Fixes H4)
    // =========================================================================
    internal sealed class NvapiReadAddrSelector
    {
        private byte latchedAddr = 0;

        public byte LatchedAddress { get { return latchedAddr; } }

        /// <summary>
        /// Probes 0x6F then 0x6E until one produces a checksum-valid DDC/CI reply frame,
        /// then permanently latches that address for the rest of the session.
        /// Never latches on garbage bytes that merely happen to start with 0x6E.
        /// </summary>
        public bool ReadWithProbe(byte[] recvBuf, Func<byte, byte[], bool> rawRead)
        {
            if (latchedAddr != 0)
            {
                DdcCommandPolicy.CheckI2cAddress(latchedAddr);
                return rawRead(latchedAddr, recvBuf);
            }

            byte[] candidates = new byte[] { DdcFrames.DDC_READ_ADDR, DdcFrames.DDC_WRITE_ADDR };
            byte[] fallbackBuf = null;
            bool anySuccess = false;

            for (int i = 0; i < candidates.Length; i++)
            {
                byte addr = candidates[i];
                DdcCommandPolicy.CheckI2cAddress(addr);
                byte[] attemptBuf = new byte[recvBuf.Length];
                if (rawRead(addr, attemptBuf))
                {
                    if (DdcFrames.IsChecksumValidDdcReply(attemptBuf))
                    {
                        latchedAddr = addr;
                        Array.Copy(attemptBuf, 0, recvBuf, 0, recvBuf.Length);
                        return true;
                    }
                    if (!anySuccess)
                    {
                        anySuccess = true;
                        fallbackBuf = attemptBuf;
                    }
                }
            }

            if (anySuccess && fallbackBuf != null)
            {
                Array.Copy(fallbackBuf, 0, recvBuf, 0, recvBuf.Length);
                return true;
            }
            return false;
        }
    }

    // =========================================================================
    // NVIDIA GeForce / RTX Backend (System32\nvapi64.dll)
    // =========================================================================
    internal sealed class NvidiaNvapiSession : IDdcSession
    {
        private const int NVAPI_OK = 0;
        private const int NVAPI_MAX_PHYSICAL_GPUS = 64;
        private const uint NVAPI_I2C_SPEED_DEPRECATED = 0xFFFF;
        private const uint NVAPI_I2C_SPEED_DEFAULT = 0;

        // Verified NVAPI nvapi_QueryInterface function IDs
        private const uint ID_Initialize           = 0x0150E828;
        private const uint ID_Unload               = 0xD22BDD7E;
        private const uint ID_EnumPhysicalGPUs     = 0xE5AC921F;
        private const uint ID_GPU_GetActiveOutputs = 0xE3E89B6F;
        private const uint ID_GPU_GetOutputType    = 0x40A505E4;
        private const uint ID_GPU_GetEDID          = 0x37D32E69;
        private const uint ID_I2CRead              = 0x2FDE12C5;
        private const uint ID_I2CWrite             = 0xE812EB07;

        // Exact MSVC x64 (#pragma pack(push, 8)) NV_I2C_INFO_V3 layout (64 bytes)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NV_I2C_INFO_V3
        {
            public uint version;
            public uint displayMask;
            public byte bIsDDCPort;
            public byte i2cDevAddress;
            public IntPtr pbI2cRegAddress;
            public uint regAddrSize;
            public IntPtr pbData;
            public uint cbSize;
            public uint i2cSpeed;
            public uint i2cSpeedKhz;
            public byte portId;
            public uint bIsPortIdSet;
        }

        // Exact MSVC x64 NV_EDID_V3 layout (272 bytes)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NV_EDID_V3
        {
            public uint version;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public byte[] EDID_Data;
            public uint sizeofEDID;
            public uint edidId;
            public uint offset;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr PfnQueryInterface(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnUnload();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnEnumPhysicalGPUs([Out] IntPtr[] handles, out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnGetActiveOutputs(IntPtr hGpu, out uint outputMask);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnGetOutputType(IntPtr hGpu, uint outputId, out int outputType);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnGetEdid(IntPtr hGpu, uint displayOutputId, ref NV_EDID_V3 edid);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnI2CTransfer(IntPtr hGpu, ref NV_I2C_INFO_V3 i2cInfo);

        // Process-lifetime NVAPI singleton state (never call NvAPI_Unload or FreeLibrary repeatedly)
        private static readonly object NvInitLock = new object();
        private static IntPtr s_hDll = IntPtr.Zero;
        private static bool s_initialized = false;
        private static PfnEnumPhysicalGPUs s_fnEnumGpus;
        private static PfnGetActiveOutputs s_fnActiveOutputs;
        private static PfnGetOutputType s_fnOutputType;
        private static PfnGetEdid s_fnGetEdid;
        private static PfnI2CTransfer s_fnI2CRead;
        private static PfnI2CTransfer s_fnI2CWrite;

        private IntPtr hPhysicalGpu;
        private uint displayMask;
        private readonly NvapiReadAddrSelector readAddrSelector = new NvapiReadAddrSelector();

        public string GpuVendor { get { return "NVIDIA"; } }
        public string Connector { get; private set; }
        public string EdidModel { get; private set; }

        private static T QueryDelegate<T>(PfnQueryInterface qi, uint id) where T : class
        {
            IntPtr p = qi(id);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private static bool EnsureInitialized(out string diagnostic)
        {
            diagnostic = null;
            lock (NvInitLock)
            {
                if (s_initialized) return true;

                if (s_hDll == IntPtr.Zero)
                {
                    s_hDll = NativeDllLoader.LoadSystemLibrary("nvapi64.dll");
                    if (s_hDll == IntPtr.Zero)
                    {
                        diagnostic = "NVIDIA NVAPI (System32\\nvapi64.dll) not installed.";
                        return false;
                    }
                }

                IntPtr pQi = NativeDllLoader.GetProcAddress(s_hDll, "nvapi_QueryInterface");
                if (pQi == IntPtr.Zero)
                {
                    diagnostic = "nvapi_QueryInterface not found.";
                    return false;
                }

                var qi = (PfnQueryInterface)Marshal.GetDelegateForFunctionPointer(pQi, typeof(PfnQueryInterface));
                var fnInit = QueryDelegate<PfnInitialize>(qi, ID_Initialize);
                s_fnEnumGpus = QueryDelegate<PfnEnumPhysicalGPUs>(qi, ID_EnumPhysicalGPUs);
                s_fnActiveOutputs = QueryDelegate<PfnGetActiveOutputs>(qi, ID_GPU_GetActiveOutputs);
                s_fnOutputType = QueryDelegate<PfnGetOutputType>(qi, ID_GPU_GetOutputType);
                s_fnGetEdid = QueryDelegate<PfnGetEdid>(qi, ID_GPU_GetEDID);
                s_fnI2CRead = QueryDelegate<PfnI2CTransfer>(qi, ID_I2CRead);
                s_fnI2CWrite = QueryDelegate<PfnI2CTransfer>(qi, ID_I2CWrite);

                if (fnInit == null || s_fnEnumGpus == null || s_fnActiveOutputs == null ||
                    s_fnGetEdid == null || s_fnI2CWrite == null || s_fnI2CRead == null)
                {
                    diagnostic = "Required NVAPI entry points unavailable.";
                    return false;
                }

                if (fnInit() != NVAPI_OK)
                {
                    diagnostic = "NvAPI_Initialize failed.";
                    return false;
                }

                s_initialized = true;
                return true;
            }
        }

        public static NvidiaNvapiSession TryOpen(out string diagnostic)
        {
            if (!EnsureInitialized(out diagnostic))
                return null;

            try
            {
                IntPtr[] gpus = new IntPtr[NVAPI_MAX_PHYSICAL_GPUS];
                int gpuCount = 0;
                if (s_fnEnumGpus(gpus, out gpuCount) != NVAPI_OK || gpuCount <= 0)
                {
                    diagnostic = "No NVIDIA physical GPUs found.";
                    return null;
                }

                uint edidVer3 = (3u << 16) | (uint)Marshal.SizeOf(typeof(NV_EDID_V3));
                var seenEdids = new List<string>();

                for (int g = 0; g < gpuCount; g++)
                {
                    uint activeMask = 0;
                    if (s_fnActiveOutputs(gpus[g], out activeMask) != NVAPI_OK || activeMask == 0)
                        continue;

                    for (int bit = 0; bit < 32; bit++)
                    {
                        uint mask = 1u << bit;
                        if ((activeMask & mask) == 0) continue;

                        var edid = new NV_EDID_V3
                        {
                            version = edidVer3,
                            EDID_Data = new byte[256],
                            sizeofEDID = 0,
                            edidId = 0,
                            offset = 0
                        };

                        if (s_fnGetEdid(gpus[g], mask, ref edid) == NVAPI_OK && edid.sizeofEDID >= 12)
                        {
                            string matched = EdidVerifier.MatchSupportedModel(edid.EDID_Data);
                            if (matched != null)
                            {
                                string conn = "Digital (~EDID)";
                                if (edid.sizeofEDID >= 21 && edid.EDID_Data[20] >= 0x80)
                                {
                                    int iface = edid.EDID_Data[20] & 0x0F;
                                    if (iface == 5) conn = "DisplayPort (~EDID)";
                                    else if (iface == 2 || iface == 3) conn = "HDMI (~EDID)";
                                }
                                return new NvidiaNvapiSession
                                {
                                    hPhysicalGpu = gpus[g],
                                    displayMask = mask,
                                    Connector = conn,
                                    EdidModel = matched
                                };
                            }
                            string pnp = EdidVerifier.FormatPnpId(edid.EDID_Data);
                            if (pnp != null && !seenEdids.Contains(pnp)) seenEdids.Add(pnp);
                        }
                    }
                }

                string seenSuffix = seenEdids.Count > 0 ? (" Active EDIDs: " + string.Join(", ", seenEdids.ToArray()) + ".") : "";
                diagnostic = "NVIDIA NVAPI active, but Xiaomi/Redmi G Pro 27i (XMI27B2 / XMIB015) not found on active outputs." + seenSuffix;
                return null;
            }
            catch (Exception ex)
            {
                diagnostic = "NVIDIA NVAPI error: " + ex.Message;
                return null;
            }
        }

        public bool WriteDdcPayload(byte[] payload)
        {
            DdcCommandPolicy.CheckI2cAddress(DdcFrames.DDC_WRITE_ADDR);
            DdcCommandPolicy.CheckPayload(payload);

            byte[] full = DdcFrames.BuildWriteFrame(payload);
            byte[] regAddr = new byte[] { full[1] }; // 0x51
            int dataLen = full.Length - 2;
            byte[] data = new byte[dataLen];
            Array.Copy(full, 2, data, 0, dataLen);

            IntPtr pReg = Marshal.AllocHGlobal(1);
            IntPtr pData = Marshal.AllocHGlobal(dataLen);
            try
            {
                Marshal.Copy(regAddr, 0, pReg, 1);
                Marshal.Copy(data, 0, pData, dataLen);

                var info = new NV_I2C_INFO_V3
                {
                    version = (3u << 16) | (uint)Marshal.SizeOf(typeof(NV_I2C_INFO_V3)),
                    displayMask = displayMask,
                    bIsDDCPort = 1,
                    i2cDevAddress = DdcFrames.DDC_WRITE_ADDR,
                    pbI2cRegAddress = pReg,
                    regAddrSize = 1,
                    pbData = pData,
                    cbSize = (uint)dataLen,
                    i2cSpeed = NVAPI_I2C_SPEED_DEPRECATED,
                    i2cSpeedKhz = NVAPI_I2C_SPEED_DEFAULT,
                    portId = 0,
                    bIsPortIdSet = 0
                };

                return s_fnI2CWrite(hPhysicalGpu, ref info) == NVAPI_OK;
            }
            finally
            {
                Marshal.FreeHGlobal(pReg);
                Marshal.FreeHGlobal(pData);
            }
        }

        public bool ReadDdcRaw(byte[] recvBuf)
        {
            IntPtr pData = Marshal.AllocHGlobal(recvBuf.Length);
            byte[] zeros = new byte[recvBuf.Length];
            try
            {
                return readAddrSelector.ReadWithProbe(recvBuf, delegate(byte addr, byte[] dest)
                {
                    // Zero unmanaged buffer before every read so short driver reads never expose heap garbage (#16).
                    Marshal.Copy(zeros, 0, pData, dest.Length);
                    var info = new NV_I2C_INFO_V3
                    {
                        version = (3u << 16) | (uint)Marshal.SizeOf(typeof(NV_I2C_INFO_V3)),
                        displayMask = displayMask,
                        bIsDDCPort = 1,
                        i2cDevAddress = addr,
                        pbI2cRegAddress = IntPtr.Zero,
                        regAddrSize = 0,
                        pbData = pData,
                        cbSize = (uint)dest.Length,
                        i2cSpeed = NVAPI_I2C_SPEED_DEPRECATED,
                        i2cSpeedKhz = NVAPI_I2C_SPEED_DEFAULT,
                        portId = 0,
                        bIsPortIdSet = 0
                    };

                    if (s_fnI2CRead(hPhysicalGpu, ref info) == NVAPI_OK)
                    {
                        Marshal.Copy(pData, dest, 0, dest.Length);
                        return true;
                    }
                    return false;
                });
            }
            finally
            {
                Marshal.FreeHGlobal(pData);
            }
        }

        public void Dispose()
        {
            // Intentionally keep nvapi64.dll loaded and initialized for process lifetime to avoid
            // known driver thread/TLS instability when repeatedly unloading/reloading NVAPI.
        }
    }

    // =========================================================================
    // Testable Intel IGCL Read-Mode Latching Helper
    // =========================================================================
    internal sealed class IgclReadModeSelector
    {
        private bool latched = false;
        private byte latchedAddr = 0;
        private uint latchedOffset = 0;

        public bool IsLatched { get { return latched; } }
        public byte LatchedAddress { get { return latchedAddr; } }
        public uint LatchedOffset { get { return latchedOffset; } }

        /// <summary>
        /// Probes strictly allowlisted DDC/CI read modes (0x6F/0x00, 0x6E/0x00, 0x6E/0x51, 0x6F/0x51)
        /// until one returns a checksum-valid DDC/CI reply frame, then permanently latches that mode
        /// for the remainder of the session. Never latches on garbage bytes.
        /// </summary>
        public bool ReadWithProbe(byte[] recvBuf, Func<byte, uint, byte[], bool> rawRead)
        {
            if (latched)
            {
                DdcCommandPolicy.CheckI2cAddress(latchedAddr);
                return rawRead(latchedAddr, latchedOffset, recvBuf);
            }

            byte[] candidateAddrs = new byte[]
            {
                DdcFrames.DDC_READ_ADDR,
                DdcFrames.DDC_WRITE_ADDR,
                DdcFrames.DDC_WRITE_ADDR,
                DdcFrames.DDC_READ_ADDR
            };
            uint[] candidateOffsets = new uint[]
            {
                0x00u,
                0x00u,
                DdcFrames.DDC_HOST_SRC,
                DdcFrames.DDC_HOST_SRC
            };

            byte[] fallbackBuf = null;
            bool anySuccess = false;

            for (int i = 0; i < candidateAddrs.Length; i++)
            {
                byte addr = candidateAddrs[i];
                uint offset = candidateOffsets[i];
                DdcCommandPolicy.CheckI2cAddress(addr);
                byte[] attemptBuf = new byte[recvBuf.Length];
                if (rawRead(addr, offset, attemptBuf))
                {
                    if (DdcFrames.IsChecksumValidDdcReply(attemptBuf))
                    {
                        latched = true;
                        latchedAddr = addr;
                        latchedOffset = offset;
                        Array.Copy(attemptBuf, 0, recvBuf, 0, recvBuf.Length);
                        return true;
                    }
                    if (!anySuccess)
                    {
                        anySuccess = true;
                        fallbackBuf = attemptBuf;
                    }
                }
            }

            if (anySuccess && fallbackBuf != null)
            {
                Array.Copy(fallbackBuf, 0, recvBuf, 0, recvBuf.Length);
                return true;
            }
            return false;
        }
    }

    // =========================================================================
    // Intel Graphics Backend (System32\ControlLib.dll - IGCL ctlI2CAccess)
    // Covers 11th-gen+ Intel Core UHD / Iris Xe iGPUs and discrete Intel Arc GPUs.
    // =========================================================================
    internal sealed class IntelIgclSession : IDdcSession
    {
        internal const uint CTL_RESULT_SUCCESS = 0x00000000u;
        internal const uint CTL_RESULT_SUCCESS_STILL_OPEN_BY_ANOTHER_CALLER = 0x00000001u;
        internal const uint CTL_RESULT_ERROR_INSUFFICIENT_PERMISSIONS_V10 = 0x40000005u;
        internal const uint CTL_RESULT_ERROR_INSUFFICIENT_PERMISSIONS = 0x40000006u;
        internal const uint CTL_RESULT_ERROR_UNSUPPORTED_VERSION_V10 = 0x40000008u;
        internal const uint CTL_RESULT_ERROR_UNSUPPORTED_VERSION = 0x40000009u;
        internal const uint CTL_RESULT_ERROR_INVALID_SIZE_V10 = 0x4000000Du;
        internal const uint CTL_RESULT_ERROR_INVALID_SIZE = 0x4000000Fu;
        internal const uint CTL_INIT_ARGS_LEGACY_V10_SIZE = 20u; // Pre-ApplicationUID ctl_init_args_t (e.g. ControlLib 1.0.10)

        internal const int CTL_OPERATION_TYPE_READ = 1;
        internal const int CTL_OPERATION_TYPE_WRITE = 2;

        internal const int CTL_DISPLAY_OUTPUT_TYPES_INVALID = 0;
        internal const int CTL_DISPLAY_OUTPUT_TYPES_DISPLAYPORT = 1;
        internal const int CTL_DISPLAY_OUTPUT_TYPES_HDMI = 2;
        internal const int CTL_DISPLAY_OUTPUT_TYPES_DVI = 3;
        internal const int CTL_DISPLAY_OUTPUT_TYPES_MIPI = 4;
        internal const int CTL_DISPLAY_OUTPUT_TYPES_CRT = 5;

        internal const uint CTL_DISPLAY_CONFIG_FLAG_DISPLAY_ACTIVE = 1u << 0;
        internal const uint CTL_DISPLAY_CONFIG_FLAG_DISPLAY_ATTACHED = 1u << 1;
        internal const uint CTL_DISPLAY_CONFIG_FLAG_IS_DONGLE_CONNECTED_TO_ENCODER = 1u << 2;

        internal const uint CTL_I2C_FLAG_1BYTE_INDEX = 1u << 1;
        internal const int CTL_I2C_MAX_DATA_SIZE = 0x0080; // 128 bytes
        private const uint EDID_I2C_READ_ADDR = 0xA0u;     // Strictly read-only EDID ROM address

        private static uint MakeVersion(uint major, uint minor)
        {
            return (major << 16) | (minor & 0x0000FFFFu);
        }

        // Exact MSVC x64 layout: 16 bytes, align 4 (matches ctl_application_id_t)
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct ctl_application_id_t
        {
            public uint Data1;
            public ushort Data2;
            public ushort Data3;
            public byte Data4_0;
            public byte Data4_1;
            public byte Data4_2;
            public byte Data4_3;
            public byte Data4_4;
            public byte Data4_5;
            public byte Data4_6;
            public byte Data4_7;
        }

        // Exact MSVC x64 layout: 36 bytes, align 4 (matches ctl_init_args_t)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct ctl_init_args_t
        {
            public uint Size;
            public byte Version;
            public uint AppVersion;
            public uint flags;
            public uint SupportedVersion;
            public ctl_application_id_t ApplicationUID;
        }

        // Exact MSVC x64 layout: 16 bytes, align 8 (union of uint32_t and { void* pData; uint32_t size; })
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct ctl_os_display_encoder_identifier_t
        {
            public IntPtr pDataOrWinId;
            public uint SizeField;
        }

        // Exact MSVC x64 layout: 3 bytes, align 1 (matches ctl_revision_datatype_t)
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct ctl_revision_datatype_t
        {
            public byte major_version;
            public byte minor_version;
            public byte revision_version;
        }

        // Exact MSVC x64 layout: 64 bytes, align 8 (matches ctl_display_timing_t)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct ctl_display_timing_t
        {
            public uint Size;
            public byte Version;
            public ulong PixelClock;
            public uint HActive;
            public uint VActive;
            public uint HTotal;
            public uint VTotal;
            public uint HBlank;
            public uint VBlank;
            public uint HSync;
            public uint VSync;
            public float RefreshRate;
            public int SignalStandard;
            public byte VicId;
        }

        // Exact MSVC x64 layout: 200 bytes, align 8 (matches ctl_display_properties_t)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct ctl_display_properties_t
        {
            public uint Size;
            public byte Version;
            public ctl_os_display_encoder_identifier_t Os_display_encoder_handle;
            public int Type;
            public int AttachedDisplayMuxType;
            public int ProtocolConverterOutput;
            public ctl_revision_datatype_t SupportedSpec;
            public uint SupportedOutputBPCFlags;
            public uint ProtocolConverterType;
            public uint DisplayConfigFlags;
            public uint FeatureEnabledFlags;
            public uint FeatureSupportedFlags;
            public uint AdvancedFeatureEnabledFlags;
            public uint AdvancedFeatureSupportedFlags;
            public ctl_display_timing_t Display_Timing_Info;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public uint[] ReservedFields;
        }

        // Exact MSVC x64 layout: 168 bytes, align 8 (matches ctl_i2c_access_args_t)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct ctl_i2c_access_args_t
        {
            public uint Size;
            public byte Version;
            public uint DataSize;
            public uint Address;
            public int OpType;
            public uint Offset;
            public uint Flags;
            public ulong RAD;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = CTL_I2C_MAX_DATA_SIZE)]
            public byte[] Data;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlInit(ref ctl_init_args_t pInitDesc, out IntPtr phApiHandle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlEnumerateDevices(IntPtr hApiHandle, ref uint pCount, [Out] IntPtr[] phDevices);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlEnumerateDevicesLegacy(ref uint pCount, [Out] IntPtr[] phDevices);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlEnumerateDisplayOutputs(IntPtr hDeviceAdapter, ref uint pCount, [Out] IntPtr[] phDisplayOutputs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlGetDisplayProperties(IntPtr hDisplayOutput, ref ctl_display_properties_t pProperties);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint PfnCtlI2CAccess(IntPtr hDisplayOutput, ref ctl_i2c_access_args_t pI2cAccessArgs);

        // Process-lifetime IGCL singleton state (never call ctlClose or FreeLibrary repeatedly)
        private static readonly object IgclInitLock = new object();
        private static IntPtr s_hDll = IntPtr.Zero;
        private static IntPtr s_hApi = IntPtr.Zero;
        private static bool s_initialized = false;
        private static bool s_useLegacyEnumDevices = false;
        private static PfnCtlEnumerateDevices s_fnEnumDevices;
        private static PfnCtlEnumerateDevicesLegacy s_fnEnumDevicesLegacy;
        private static PfnCtlEnumerateDisplayOutputs s_fnEnumDisplays;
        private static PfnCtlGetDisplayProperties s_fnGetDisplayProps;
        private static PfnCtlI2CAccess s_fnI2CAccess;

        private IntPtr hDisplayOutput;
        private readonly IgclReadModeSelector readModeSelector = new IgclReadModeSelector();

        public string GpuVendor { get { return "Intel"; } }
        public string Connector { get; private set; }
        public string EdidModel { get; private set; }

        internal static string FormatConnector(int outputType, int protocolConverterOutput, uint displayConfigFlags)
        {
            int effectiveType = ((displayConfigFlags & CTL_DISPLAY_CONFIG_FLAG_IS_DONGLE_CONNECTED_TO_ENCODER) != 0 &&
                                 protocolConverterOutput != CTL_DISPLAY_OUTPUT_TYPES_INVALID)
                ? protocolConverterOutput
                : outputType;

            if (effectiveType == CTL_DISPLAY_OUTPUT_TYPES_DISPLAYPORT) return "DisplayPort";
            if (effectiveType == CTL_DISPLAY_OUTPUT_TYPES_HDMI) return "HDMI";
            if (effectiveType == CTL_DISPLAY_OUTPUT_TYPES_DVI) return "DVI";
            if (effectiveType == CTL_DISPLAY_OUTPUT_TYPES_MIPI) return "MIPI";
            if (effectiveType == CTL_DISPLAY_OUTPUT_TYPES_CRT) return "CRT";
            return "Port " + effectiveType;
        }

        private static bool IsSuccess(uint result)
        {
            return result == CTL_RESULT_SUCCESS || result == CTL_RESULT_SUCCESS_STILL_OPEN_BY_ANOTHER_CALLER;
        }

        private static bool EnsureInitialized(out string diagnostic)
        {
            diagnostic = null;
            lock (IgclInitLock)
            {
                if (s_initialized) return true;

                if (s_hDll == IntPtr.Zero)
                {
                    s_hDll = NativeStdoutSuppressor.LoadSystemLibraryWithNullStdOut("ControlLib.dll");
                    if (s_hDll == IntPtr.Zero)
                    {
                        diagnostic = "Intel IGCL (System32\\ControlLib.dll) not installed.";
                        return false;
                    }
                }

                IntPtr pInit = NativeDllLoader.GetProcAddress(s_hDll, "ctlInit");
                IntPtr pEnumDev = NativeDllLoader.GetProcAddress(s_hDll, "ctlEnumerateDevices");
                IntPtr pEnumDisp = NativeDllLoader.GetProcAddress(s_hDll, "ctlEnumerateDisplayOutputs");
                IntPtr pGetProps = NativeDllLoader.GetProcAddress(s_hDll, "ctlGetDisplayProperties");
                IntPtr pI2c = NativeDllLoader.GetProcAddress(s_hDll, "ctlI2CAccess");

                if (pInit == IntPtr.Zero || pEnumDev == IntPtr.Zero || pEnumDisp == IntPtr.Zero ||
                    pGetProps == IntPtr.Zero || pI2c == IntPtr.Zero)
                {
                    diagnostic = "Intel IGCL exports incomplete in System32\\ControlLib.dll.";
                    return false;
                }

                var fnInit = (PfnCtlInit)Marshal.GetDelegateForFunctionPointer(pInit, typeof(PfnCtlInit));
                s_fnEnumDevices = (PfnCtlEnumerateDevices)Marshal.GetDelegateForFunctionPointer(pEnumDev, typeof(PfnCtlEnumerateDevices));
                s_fnEnumDevicesLegacy = (PfnCtlEnumerateDevicesLegacy)Marshal.GetDelegateForFunctionPointer(pEnumDev, typeof(PfnCtlEnumerateDevicesLegacy));
                s_fnEnumDisplays = (PfnCtlEnumerateDisplayOutputs)Marshal.GetDelegateForFunctionPointer(pEnumDisp, typeof(PfnCtlEnumerateDisplayOutputs));
                s_fnGetDisplayProps = (PfnCtlGetDisplayProperties)Marshal.GetDelegateForFunctionPointer(pGetProps, typeof(PfnCtlGetDisplayProperties));
                s_fnI2CAccess = (PfnCtlI2CAccess)Marshal.GetDelegateForFunctionPointer(pI2c, typeof(PfnCtlI2CAccess));

                var initArgs = new ctl_init_args_t
                {
                    Size = (uint)Marshal.SizeOf(typeof(ctl_init_args_t)),
                    Version = 0,
                    AppVersion = MakeVersion(1, 0),
                    flags = 0,
                    SupportedVersion = 0,
                    ApplicationUID = new ctl_application_id_t()
                };

                bool usedLegacyInit = false;
                IntPtr hApi = IntPtr.Zero;
                uint res = NativeStdoutSuppressor.Run(delegate()
                {
                    IntPtr localApi;
                    uint r = fnInit(ref initArgs, out localApi);
                    if (r == CTL_RESULT_ERROR_UNSUPPORTED_VERSION || r == CTL_RESULT_ERROR_UNSUPPORTED_VERSION_V10)
                    {
                        initArgs.AppVersion = MakeVersion(1, 1);
                        r = fnInit(ref initArgs, out localApi);
                    }
                    if (r == CTL_RESULT_ERROR_INVALID_SIZE_V10)
                    {
                        // Strictly gate 2-arg legacy ctlEnumerateDevices on the pre-ApplicationUID 1.0.10
                        // INVALID_SIZE_V10 (0x4000000D) code so modern 3-arg ControlLib.dll is never called
                        // with a 2-arg signature (#15).
                        initArgs.Size = CTL_INIT_ARGS_LEGACY_V10_SIZE;
                        initArgs.Version = 0;
                        initArgs.AppVersion = MakeVersion(1, 0);
                        initArgs.flags = 0;
                        initArgs.SupportedVersion = 0;
                        r = fnInit(ref initArgs, out localApi);
                        if (IsSuccess(r) && localApi != IntPtr.Zero &&
                            (initArgs.SupportedVersion >> 16) == 1u &&
                            (initArgs.SupportedVersion & 0xFFFFu) == 0u)
                        {
                            usedLegacyInit = true;
                        }
                    }
                    hApi = localApi;
                    return r;
                });

                if (!IsSuccess(res) || hApi == IntPtr.Zero)
                {
                    diagnostic = string.Format("Intel IGCL ctlInit failed (0x{0:X8}).", res);
                    return false;
                }

                s_hApi = hApi;
                s_useLegacyEnumDevices = usedLegacyInit;
                s_initialized = true;
                return true;
            }
        }

        private static uint EnumerateDevices(ref uint count, IntPtr[] devices)
        {
            uint localCount = count;
            uint res = NativeStdoutSuppressor.Run(delegate()
            {
                return s_useLegacyEnumDevices
                    ? s_fnEnumDevicesLegacy(ref localCount, devices)
                    : s_fnEnumDevices(s_hApi, ref localCount, devices);
            });
            count = localCount;
            return res;
        }

        private static uint EnumerateDisplaysSuppressed(IntPtr hDevice, ref uint count, IntPtr[] displays)
        {
            uint localCount = count;
            uint res = NativeStdoutSuppressor.Run(delegate()
            {
                return s_fnEnumDisplays(hDevice, ref localCount, displays);
            });
            count = localCount;
            return res;
        }

        private static uint GetDisplayPropertiesSuppressed(IntPtr hOut, ref ctl_display_properties_t props)
        {
            ctl_display_properties_t localProps = props;
            uint res = NativeStdoutSuppressor.Run(delegate()
            {
                return s_fnGetDisplayProps(hOut, ref localProps);
            });
            props = localProps;
            return res;
        }

        /// <summary>
        /// Strictly read-only 128-byte EDID block 0 lookup on I2C 0xA0 (never writes to 0xA0).
        /// Supports both single 128-byte reads and 16-byte chunked reads for DP AUX transports.
        /// </summary>
        private static bool TryReadEdidReadOnly(IntPtr hOutput, out byte[] edid)
        {
            edid = new byte[128];
            uint structSize = (uint)Marshal.SizeOf(typeof(ctl_i2c_access_args_t));
            uint[] flagCandidates = new uint[] { CTL_I2C_FLAG_1BYTE_INDEX, 0u };

            // Attempt 1: Single 128-byte read from offset 0
            for (int f = 0; f < flagCandidates.Length; f++)
            {
                var args = new ctl_i2c_access_args_t
                {
                    Size = structSize,
                    Version = 0,
                    DataSize = 128u,
                    Address = EDID_I2C_READ_ADDR,
                    OpType = CTL_OPERATION_TYPE_READ,
                    Offset = 0u,
                    Flags = flagCandidates[f],
                    RAD = 0UL,
                    Data = new byte[CTL_I2C_MAX_DATA_SIZE]
                };

                if (s_fnI2CAccess(hOutput, ref args) == CTL_RESULT_SUCCESS && args.Data != null)
                {
                    Array.Copy(args.Data, 0, edid, 0, 128);
                    if (EdidVerifier.HasValidEdidHeader(edid))
                        return true;
                }
            }

            // Attempt 2: 8 x 16-byte chunked read (for DisplayPort I2C-over-AUX 16-byte burst limits)
            for (int f = 0; f < flagCandidates.Length; f++)
            {
                Array.Clear(edid, 0, edid.Length);
                bool allOk = true;
                for (int off = 0; off < 128; off += 16)
                {
                    var args = new ctl_i2c_access_args_t
                    {
                        Size = structSize,
                        Version = 0,
                        DataSize = 16u,
                        Address = EDID_I2C_READ_ADDR,
                        OpType = CTL_OPERATION_TYPE_READ,
                        Offset = (uint)off,
                        Flags = flagCandidates[f],
                        RAD = 0UL,
                        Data = new byte[CTL_I2C_MAX_DATA_SIZE]
                    };

                    if (s_fnI2CAccess(hOutput, ref args) != CTL_RESULT_SUCCESS || args.Data == null)
                    {
                        allOk = false;
                        break;
                    }
                    Array.Copy(args.Data, 0, edid, off, 16);
                }

                if (allOk && EdidVerifier.HasValidEdidHeader(edid))
                    return true;
            }

            return false;
        }

        public static IntelIgclSession TryOpen(out string diagnostic)
        {
            if (!EnsureInitialized(out diagnostic))
                return null;

            try
            {
                uint devCount = 0;
                uint devRes = EnumerateDevices(ref devCount, null);
                if (!IsSuccess(devRes) || devCount == 0)
                {
                    diagnostic = string.Format("No Intel graphics adapters found via IGCL (res=0x{0:X8}, count={1}).", devRes, devCount);
                    return null;
                }

                IntPtr[] devices = new IntPtr[devCount];
                uint devCap = devCount;
                devRes = EnumerateDevices(ref devCap, devices);
                uint devLimit = devCap < (uint)devices.Length ? devCap : (uint)devices.Length;
                if (!IsSuccess(devRes) || devLimit == 0)
                {
                    diagnostic = string.Format("Intel IGCL ctlEnumerateDevices failed (0x{0:X8}).", devRes);
                    return null;
                }

                uint propsSize = (uint)Marshal.SizeOf(typeof(ctl_display_properties_t));
                var seenEdids = new List<string>();

                for (uint d = 0; d < devLimit; d++)
                {
                    if (devices[d] == IntPtr.Zero) continue;

                    uint dispCount = 0;
                    uint dispRes = EnumerateDisplaysSuppressed(devices[d], ref dispCount, null);
                    if (!IsSuccess(dispRes) || dispCount == 0) continue;

                    IntPtr[] displays = new IntPtr[dispCount];
                    uint dispCap = dispCount;
                    dispRes = EnumerateDisplaysSuppressed(devices[d], ref dispCap, displays);
                    uint dispLimit = dispCap < (uint)displays.Length ? dispCap : (uint)displays.Length;
                    if (!IsSuccess(dispRes) || dispLimit == 0) continue;

                    for (uint o = 0; o < dispLimit; o++)
                    {
                        IntPtr hOut = displays[o];
                        if (hOut == IntPtr.Zero) continue;

                        var props = new ctl_display_properties_t
                        {
                            Size = propsSize,
                            Version = 0,
                            ReservedFields = new uint[16]
                        };

                        if (GetDisplayPropertiesSuppressed(hOut, ref props) != CTL_RESULT_SUCCESS)
                            continue;

                        if ((props.DisplayConfigFlags & CTL_DISPLAY_CONFIG_FLAG_DISPLAY_ATTACHED) == 0)
                            continue;

                        byte[] edid;
                        if (TryReadEdidReadOnly(hOut, out edid))
                        {
                            string matched = EdidVerifier.MatchSupportedModel(edid);
                            if (matched != null)
                            {
                                return new IntelIgclSession
                                {
                                    hDisplayOutput = hOut,
                                    Connector = FormatConnector(props.Type, props.ProtocolConverterOutput, props.DisplayConfigFlags),
                                    EdidModel = matched
                                };
                            }
                            string pnp = EdidVerifier.FormatPnpId(edid);
                            if (pnp != null && !seenEdids.Contains(pnp)) seenEdids.Add(pnp);
                        }
                    }
                }

                string seenSuffix = seenEdids.Count > 0 ? (" Active EDIDs: " + string.Join(", ", seenEdids.ToArray()) + ".") : "";
                diagnostic = "Intel IGCL active, but Xiaomi/Redmi G Pro 27i (XMI27B2 / XMIB015) not found on Intel outputs." + seenSuffix;
                return null;
            }
            catch (Exception ex)
            {
                diagnostic = "Intel IGCL error: " + ex.Message;
                return null;
            }
        }

        public bool WriteDdcPayload(byte[] payload)
        {
            DdcCommandPolicy.CheckI2cAddress(DdcFrames.DDC_WRITE_ADDR);
            DdcCommandPolicy.CheckPayload(payload);

            byte[] full = DdcFrames.BuildWriteFrame(payload);
            int dataLen = full.Length - 2;
            if (dataLen <= 0 || dataLen > CTL_I2C_MAX_DATA_SIZE)
                return false;

            var args = new ctl_i2c_access_args_t
            {
                Size = (uint)Marshal.SizeOf(typeof(ctl_i2c_access_args_t)),
                Version = 0,
                DataSize = (uint)dataLen,
                Address = DdcFrames.DDC_WRITE_ADDR,
                OpType = CTL_OPERATION_TYPE_WRITE,
                Offset = full[1], // 0x51 (DDC/CI host source subaddress)
                Flags = 0u,
                RAD = 0UL,
                Data = new byte[CTL_I2C_MAX_DATA_SIZE]
            };
            Array.Copy(full, 2, args.Data, 0, dataLen);

            uint res = s_fnI2CAccess(hDisplayOutput, ref args);
            if (res == CTL_RESULT_ERROR_INSUFFICIENT_PERMISSIONS ||
                (s_useLegacyEnumDevices && res == CTL_RESULT_ERROR_INSUFFICIENT_PERMISSIONS_V10))
            {
                throw new DdcProtocolException(string.Format(
                    "Intel IGCL ctlI2CAccess write denied (CTL_RESULT_ERROR_INSUFFICIENT_PERMISSIONS / 0x{0:X8}). " +
                    "Intel IGCL requires Administrator privileges for DDC/CI I2C write transactions; run XiaomiDimming as Administrator.",
                    res), "Run as Admin (Intel IGCL)");
            }
            return res == CTL_RESULT_SUCCESS;
        }

        public bool ReadDdcRaw(byte[] recvBuf)
        {
            if (recvBuf == null || recvBuf.Length == 0 || recvBuf.Length > CTL_I2C_MAX_DATA_SIZE)
                return false;

            uint structSize = (uint)Marshal.SizeOf(typeof(ctl_i2c_access_args_t));
            return readModeSelector.ReadWithProbe(recvBuf, delegate(byte addr, uint offset, byte[] dest)
            {
                DdcCommandPolicy.CheckI2cAddress(addr);
                var args = new ctl_i2c_access_args_t
                {
                    Size = structSize,
                    Version = 0,
                    DataSize = (uint)dest.Length,
                    Address = addr,
                    OpType = CTL_OPERATION_TYPE_READ,
                    Offset = offset,
                    Flags = 0u,
                    RAD = 0UL,
                    Data = new byte[CTL_I2C_MAX_DATA_SIZE]
                };

                uint res = s_fnI2CAccess(hDisplayOutput, ref args);
                if (res == CTL_RESULT_SUCCESS && args.Data != null && args.DataSize > 0)
                {
                    int copyLen = dest.Length;
                    if (args.DataSize < (uint)copyLen)
                        copyLen = (int)args.DataSize;
                    Array.Copy(args.Data, 0, dest, 0, copyLen);
                    return true;
                }
                return false;
            });
        }

        public void Dispose()
        {
            // Intentionally keep ControlLib.dll loaded and initialized for process lifetime to avoid
            // driver instability when repeatedly closing/unloading IGCL across sessions.
        }
    }

    // =========================================================================
    // Testable Protocol & Local Dimming Engine (Used by Both App & SelfTests)
    // =========================================================================
    internal sealed class DimmingEngine
    {
        public const int DefaultStatusDeadlineMs = 4500;
        public const int DefaultSetDeadlineMs    = 8500;
        public const int RollbackDeadlineMs      = 2500;
        public const long BootTimestampToleranceTicks = 15L * TimeSpan.TicksPerSecond;

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        public static long GetCurrentBootTimestampUtcTicks()
        {
            return DateTime.UtcNow.Ticks - (long)(GetTickCount64() * (ulong)TimeSpan.TicksPerMillisecond);
        }

        public int RollbackBudgetMs = RollbackDeadlineMs;
        public int PostRollbackMeasureBudgetMs = 1500;

        private readonly IBufferPrimer primer;
        private readonly FirmwareFingerprint[] allowedFingerprints;
        private readonly bool allowUnknownFirmware;
        private readonly Action<int> sleep;
        private readonly string pwmHandoffStatePath;
        private readonly Func<long> bootTicksProvider;
        private readonly Func<bool> isHdrActiveProvider;
        private FirmwareGateResult cachedGate;
        private readonly bool[] hasConfirmedPreserved = new bool[7];
        private readonly byte[] confirmedPreservedBits = new byte[7];
        private bool hasConfirmed42cPreserved = false;
        private byte confirmed42cPreservedBits = 0;
        private bool enteredLdFromPwmMode = false;

        public DimmingEngine(
            IBufferPrimer primer,
            FirmwareFingerprint[] allowedFingerprints,
            bool allowUnknownFirmware,
            Action<int> sleepOverride)
            : this(primer, allowedFingerprints, allowUnknownFirmware, sleepOverride, null, null)
        {
        }

        public DimmingEngine(
            IBufferPrimer primer,
            FirmwareFingerprint[] allowedFingerprints,
            bool allowUnknownFirmware,
            Action<int> sleepOverride,
            string pwmHandoffStatePath)
            : this(primer, allowedFingerprints, allowUnknownFirmware, sleepOverride, pwmHandoffStatePath, null)
        {
        }

        public DimmingEngine(
            IBufferPrimer primer,
            FirmwareFingerprint[] allowedFingerprints,
            bool allowUnknownFirmware,
            Action<int> sleepOverride,
            string pwmHandoffStatePath,
            Func<long> bootTicksProvider)
            : this(primer, allowedFingerprints, allowUnknownFirmware, sleepOverride, pwmHandoffStatePath, bootTicksProvider, null)
        {
        }

        public DimmingEngine(
            IBufferPrimer primer,
            FirmwareFingerprint[] allowedFingerprints,
            bool allowUnknownFirmware,
            Action<int> sleepOverride,
            string pwmHandoffStatePath,
            Func<long> bootTicksProvider,
            Func<bool> isHdrActiveProvider)
        {
            this.primer = primer ?? new AdaptiveProbeOrPrimeBufferPrimer();
            this.allowedFingerprints = allowedFingerprints ?? new FirmwareFingerprint[0];
            this.allowUnknownFirmware = allowUnknownFirmware;
            this.sleep = sleepOverride ?? new Action<int>(Thread.Sleep);
            this.pwmHandoffStatePath = pwmHandoffStatePath;
            this.bootTicksProvider = bootTicksProvider ?? new Func<long>(GetCurrentBootTimestampUtcTicks);
            this.isHdrActiveProvider = isHdrActiveProvider;
            this.enteredLdFromPwmMode = LoadPwmHandoffState();
        }

        public static bool IsPwmHandoffFileActive(string path, Func<long> bootTicksProvider)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!File.Exists(path)) return false;
                string text = (File.ReadAllText(path) ?? "").Trim();
                long storedBootTicks;
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out storedBootTicks))
                {
                    try { File.Delete(path); } catch { }
                    return false;
                }
                long nowBoot = (bootTicksProvider ?? new Func<long>(GetCurrentBootTimestampUtcTicks))();
                long diff = nowBoot - storedBootTicks;
                if (diff < 0) diff = -diff;
                if (diff > BootTimestampToleranceTicks)
                {
                    try { File.Delete(path); } catch { }
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool LoadPwmHandoffState()
        {
            if (string.IsNullOrEmpty(pwmHandoffStatePath))
                return enteredLdFromPwmMode;
            enteredLdFromPwmMode = IsPwmHandoffFileActive(pwmHandoffStatePath, bootTicksProvider);
            return enteredLdFromPwmMode;
        }

        private void SavePwmHandoffState(bool entered)
        {
            enteredLdFromPwmMode = entered;
            if (string.IsNullOrEmpty(pwmHandoffStatePath))
                return;
            try
            {
                if (entered)
                {
                    string dir = Path.GetDirectoryName(pwmHandoffStatePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(pwmHandoffStatePath, bootTicksProvider().ToString(CultureInfo.InvariantCulture));
                }
                else if (File.Exists(pwmHandoffStatePath))
                {
                    File.Delete(pwmHandoffStatePath);
                }
            }
            catch { }
        }

        public FirmwareGateResult CachedGate { get { return cachedGate; } }
        public void InvalidateGate()
        {
            cachedGate = null;
            Array.Clear(hasConfirmedPreserved, 0, hasConfirmedPreserved.Length);
            hasConfirmed42cPreserved = false;
            enteredLdFromPwmMode = LoadPwmHandoffState();
            primer.ResetSessionState();
        }

        public void ReloadPwmHandoffState()
        {
            enteredLdFromPwmMode = LoadPwmHandoffState();
        }

        public bool TryReadVcp(
            IDdcSession s, byte vcpCode, Deadline deadline, OpStats stats,
            out ushort maxVal, out ushort curVal)
        {
            string unusedHex;
            return TryReadVcp(s, vcpCode, deadline, stats, out maxVal, out curVal, out unusedHex);
        }

        public bool TryReadVcp(
            IDdcSession s, byte vcpCode, Deadline deadline, OpStats stats,
            out ushort maxVal, out ushort curVal, out string rawHex)
        {
            maxVal = 0;
            curVal = 0;
            rawHex = "";
            byte[] req = DdcFrames.BuildVcpGetPayload(vcpCode);
            byte[] reply = new byte[11];

            for (int attempt = 0; !deadline.Expired; attempt++)
            {
                DdcCommandPolicy.CheckPayload(req);
                if (s.WriteDdcPayload(req))
                {
                    sleep(attempt < 4 ? 20 : 40);
                    Array.Clear(reply, 0, reply.Length);
                    if (s.ReadDdcRaw(reply) && DdcFrames.IsValidVcpReply(reply, vcpCode, out maxVal, out curVal))
                    {
                        rawHex = DdcFrames.FormatHex(reply, 11);
                        primer.NotifyVcpPrimed();
                        return true;
                    }
                }
                stats.ReadRetries++;
                sleep(10);
            }
            primer.NotifyTransportFault();
            return false;
        }

        /// <summary>
        /// Reads CMD 0xCC 0x36 (panel ID string) in 16-byte chunks so DisplayPort 1.4 AUX
        /// native 16-byte burst transfers do not truncate the 30-byte reply.
        /// </summary>
        public bool TryReadPanelId(IDdcSession s, Deadline deadline, OpStats stats, out string panelId)
        {
            string unusedHex;
            return TryReadPanelId(s, deadline, stats, out panelId, out unusedHex);
        }

        public bool TryReadPanelId(IDdcSession s, Deadline deadline, OpStats stats, out string panelId, out string rawHex)
        {
            panelId = null;
            rawHex = "";
            byte[] req = DdcFrames.BuildPanelIdPayload();
            byte[] chunk1 = new byte[16];
            byte[] chunk2 = new byte[16];
            byte[] combined = new byte[32];

            for (int attempt = 0; !deadline.Expired; attempt++)
            {
                DdcCommandPolicy.CheckPayload(req);
                if (s.WriteDdcPayload(req))
                {
                    sleep(attempt < 4 ? 40 : 55);
                    Array.Clear(chunk1, 0, chunk1.Length);
                    if (s.ReadDdcRaw(chunk1) && chunk1[0] == DdcFrames.DDC_WRITE_ADDR && (chunk1[1] & 0x80) != 0)
                    {
                        int dlen = chunk1[1] & 0x7F;
                        if (dlen > 0 && dlen + 3 <= 16)
                        {
                            if (DdcFrames.TryParsePanelIdReply(chunk1, out panelId))
                            {
                                rawHex = DdcFrames.FormatHex(chunk1, dlen + 3);
                                sleep(15);
                                return true;
                            }
                        }
                        else if (dlen > 0 && dlen + 3 <= 32)
                        {
                            Array.Clear(chunk2, 0, chunk2.Length);
                            if (s.ReadDdcRaw(chunk2))
                            {
                                Array.Copy(chunk1, 0, combined, 0, 16);
                                Array.Copy(chunk2, 0, combined, 16, 16);
                                if (DdcFrames.TryParsePanelIdReply(combined, out panelId))
                                {
                                    rawHex = DdcFrames.FormatHex(combined, dlen + 3);
                                    sleep(15);
                                    return true;
                                }
                            }
                        }
                    }
                }
                primer.NotifyTransportFault();
                stats.ReadRetries++;
                sleep(15);
            }
            return false;
        }

        /// <summary>
        /// Request-bound register read (fixes H1). Every register read in the entire codebase
        /// passes through this method. Never throws on transport timeouts; returns false instead.
        /// PolicyViolationException propagates immediately.
        /// </summary>
        public bool TryReadRegBound(
            IDdcSession s, uint addr, Deadline deadline, OpStats stats, out byte val)
        {
            val = 0;
            byte[] req = DdcFrames.BuildRegReadPayload(addr);
            DdcCommandPolicy.CheckPayload(req);
            byte[] recv = new byte[8];

            for (int attempt = 0; !deadline.Expired; attempt++)
            {
                if (!primer.EnsureReadyForRegRead(s, deadline, stats, sleep))
                    return false;

                if (deadline.Expired) return false;

                DdcCommandPolicy.CheckPayload(req);
                if (s.WriteDdcPayload(req))
                {
                    sleep(attempt < 4 ? 6 : (attempt < 8 ? 12 : 25));
                    Array.Clear(recv, 0, recv.Length);
                    if (s.ReadDdcRaw(recv))
                    {
                        if (DdcFrames.IsValidRegReply(recv))
                        {
                            val = recv[2];
                            return true;
                        }
                        // Non-6E-81 bytes returned (dropped write on PointerNotReset or VCP-shaped frame on ReplayLastReply):
                        // TX head is already proven non-6E-81; next loop iteration will still probe/prime cleanly.
                    }
                    else
                    {
                        primer.NotifyTransportFault();
                    }
                }
                else
                {
                    primer.NotifyTransportFault();
                }

                stats.ReadRetries++;
                sleep(attempt < 4 ? 2 : 8);
            }
            // Mark transport fault strictly on deadline timeout (zero overhead on normal reads/retries, #8).
            primer.NotifyTransportFault();
            return false;
        }

        public bool TryWriteRegVerified(
            IDdcSession s, uint addr, byte newVal, byte preReadVal, Deadline deadline, OpStats stats)
        {
            DdcCommandPolicy.CheckWrite(addr, newVal, preReadVal);
            byte[] req = DdcFrames.BuildRegWritePayload(addr, newVal);
            DdcCommandPolicy.CheckPayload(req);

            for (int attempt = 0; !deadline.Expired; attempt++)
            {
                if (!s.WriteDdcPayload(req))
                {
                    primer.NotifyTransportFault();
                    stats.WriteRetries++;
                    sleep(attempt < 4 ? 4 : 12);
                    continue;
                }

                sleep(attempt < 4 ? 10 : (attempt < 8 ? 16 : 25));
                byte readBack;
                if (TryReadRegBound(s, addr, deadline, stats, out readBack) && readBack == newVal)
                    return true;

                stats.WriteRetries++;
                sleep(attempt < 4 ? 4 : 10);
            }
            return false;
        }

        public FirmwareGateResult EvaluateFirmwareGate(IDdcSession s, Deadline deadline, OpStats stats)
        {
            ushort maxC9 = 0, c9 = 0, maxC8 = 0, c8 = 0, maxC6 = 0, c6 = 0, maxFD = 0, fd = 0;
            string rawC9 = "";
            bool hasC9 = TryReadVcp(s, 0xC9, deadline, stats, out maxC9, out c9, out rawC9);
            bool hasC8 = !deadline.Expired && TryReadVcp(s, 0xC8, deadline, stats, out maxC8, out c8);
            bool hasC6 = !deadline.Expired && TryReadVcp(s, 0xC6, deadline, stats, out maxC6, out c6);
            bool hasFD = !deadline.Expired && TryReadVcp(s, 0xFD, deadline, stats, out maxFD, out fd);

            string panelId = null;
            string rawPanel = "";
            bool hasPanel = !deadline.Expired && TryReadPanelId(s, deadline, stats, out panelId, out rawPanel);

            byte sig48 = 0, sigB0 = 0, reg79 = 0;
            bool hasRegs = !deadline.Expired &&
                           TryReadRegBound(s, DdcCommandPolicy.REG_SIG_48, deadline, stats, out sig48) &&
                           TryReadRegBound(s, DdcCommandPolicy.REG_SIG_B0, deadline, stats, out sigB0) &&
                           TryReadRegBound(s, DdcCommandPolicy.REG_GAIN_HI, deadline, stats, out reg79);

            string edidModel = s.EdidModel ?? "";

            // Mandatory non-skippable check 1: Panel string via CC 36
            if (!hasPanel)
            {
                return new FirmwareGateResult(
                    false, true, false, edidModel, "",
                    "Timed out reading panel ID (CMD 0xCC 0x36) from monitor.",
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }
            if (panelId.IndexOf(KnownFirmware.ExpectedPanelSubstring, StringComparison.Ordinal) < 0)
            {
                return new FirmwareGateResult(
                    false, false, false, edidModel, "",
                    string.Format("Panel ID mismatch (observed='{0}', expected substring '{1}').",
                        panelId, KnownFirmware.ExpectedPanelSubstring),
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }

            // Mandatory non-skippable check 2: Bound SC2E signature & gain-MSB sanity
            // Note: MT9800 ReadRegByte (0x0542B0) does not disable interrupts between writing bank 0x2E
            // and reading the register (~1-in-1,400 VSync ISR bank race at 180Hz). Re-read once on mismatch.
            if (hasRegs && (sig48 != 0xFF || sigB0 != 0xFF || (reg79 & 0x01) != 0) && !deadline.Expired)
            {
                byte r48b = 0, rB0b = 0, r79b = 0;
                if (TryReadRegBound(s, DdcCommandPolicy.REG_SIG_48, deadline, stats, out r48b) &&
                    TryReadRegBound(s, DdcCommandPolicy.REG_SIG_B0, deadline, stats, out rB0b) &&
                    TryReadRegBound(s, DdcCommandPolicy.REG_GAIN_HI, deadline, stats, out r79b))
                {
                    sig48 = r48b; sigB0 = rB0b; reg79 = r79b;
                }
            }
            if (!hasRegs)
            {
                return new FirmwareGateResult(
                    false, true, false, edidModel, "",
                    "Timed out reading SC2E signature registers (SC2E_48, SC2E_B0, SC2E_79).",
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }
            if (sig48 != 0xFF || sigB0 != 0xFF || (reg79 & 0x01) != 0)
            {
                return new FirmwareGateResult(
                    false, false, false, edidModel, "",
                    string.Format("SC2E register signature check failed (48=0x{0:X2}, B0=0x{1:X2}, 79=0x{2:X2}; expected 48=FF, B0=FF, 79&1=0).",
                        sig48, sigB0, reg79),
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }

            // Check 3: Multi-factor EDID + VCP firmware/controller fingerprint against allowlist
            if (allowedFingerprints.Length == 0)
            {
                if (allowUnknownFirmware)
                {
                    return new FirmwareGateResult(
                        true, false, true, edidModel, "Unverified Override",
                        "Passed panel + SC2E checks using allow_unknown_firmware override (empty allowlist).",
                        panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
                }
                return new FirmwareGateResult(
                    false, false, false, edidModel, "",
                    "Read-only mode: no verified firmware fingerprints configured in KnownFirmware.",
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }

            if (!hasC9 || !hasC8 || !hasC6 || !hasFD)
            {
                if (allowUnknownFirmware)
                {
                    return new FirmwareGateResult(
                        true, false, true, edidModel, "Unverified Override",
                        "Passed panel + SC2E checks using allow_unknown_firmware override (VCP fingerprint unreadable).",
                        panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
                }
                return new FirmwareGateResult(
                    false, deadline.Expired, false, edidModel, "",
                    string.Format("Could not read VCP firmware fingerprint (C9={0}, C8={1}, C6={2}, FD={3}).",
                        hasC9 ? "ok" : "fail", hasC8 ? "ok" : "fail", hasC6 ? "ok" : "fail", hasFD ? "ok" : "fail"),
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }

            for (int i = 0; i < allowedFingerprints.Length; i++)
            {
                var fp = allowedFingerprints[i];
                bool edidOk = string.IsNullOrEmpty(fp.EdidModel) ||
                              string.Equals(edidModel, fp.EdidModel, StringComparison.OrdinalIgnoreCase);
                if (edidOk &&
                    panelId.IndexOf(fp.PanelIdSubstring, StringComparison.Ordinal) >= 0 &&
                    c9 == fp.ExpectedVcpC9 &&
                    c8 == fp.ExpectedVcpC8 &&
                    c6 == fp.ExpectedVcpC6 &&
                    fd == fp.ExpectedVcpFD)
                {
                    return new FirmwareGateResult(
                        true, false, false, edidModel, fp.Name, "Verified (" + fp.Name + ").",
                        panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
                }
            }

            if (allowUnknownFirmware)
            {
                return new FirmwareGateResult(
                    true, false, true, edidModel, "Unverified Override",
                    string.Format("Unverified firmware override active (EDID={0} C9=0x{1:X4} C8=0x{2:X4} C6=0x{3:X4} FD=0x{4:X4}).",
                        edidModel, c9, c8, c6, fd),
                    panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
            }

            return new FirmwareGateResult(
                false, false, false, edidModel, "",
                string.Format("Model/firmware not yet verified (EDID={0} C9=0x{1:X4} C8=0x{2:X4} C6=0x{3:X4} FD=0x{4:X4}). Running read-only for safety.",
                    edidModel, c9, c8, c6, fd),
                panelId, rawPanel, hasC9, c9, rawC9, hasC8, c8, hasC6, c6, hasFD, fd, hasRegs, sig48, sigB0, reg79);
        }

        public static DimmingState DecodeState(byte r4a, byte r8c, byte r78, byte r79, byte r3e, byte r87, byte r49)
        {
            if (r4a == 0x00 && (r8c & 0x40) == 0 && (r78 & 0xF0) == 0x00 &&
                (r79 & 0x01) == 0 && (r3e & 0x0F) == 0x00 && r87 == 0xF5 && r49 == 0xF5)
            {
                return DimmingState.Off;
            }

            if (r4a == 0xFF && (r8c & 0x40) != 0 && r87 == r49)
            {
                int gain = ((r79 & 1) << 4) | (r78 >> 4);
                int p2 = r3e & 0x0F;
                if (gain == 15 && p2 == 8 && r87 == 0x00) return DimmingState.High;
                if (gain == 11 && p2 == 6 && r87 == 0x00) return DimmingState.Medium;
                if (gain == 8 && p2 == 1 && r87 == 0xF5) return DimmingState.Low;
            }

            return DimmingState.Unknown;
        }

        /// <summary>
        /// Confirms a register value via 2 consecutive agreeing bound reads to defeat the
        /// ~1-in-1,400 MT9800 180Hz VSync ISR bank-switch race in firmware ReadRegByte (0x0542B0).
        /// </summary>
        private bool TryReadRegConsensus(
            IDdcSession s, uint addr, byte firstVal, Deadline deadline, OpStats stats, out byte agreedVal)
        {
            agreedVal = firstVal;
            byte prev = firstVal;
            for (int i = 0; i < 4 && !deadline.Expired; i++)
            {
                byte cur;
                if (!TryReadRegBound(s, addr, deadline, stats, out cur))
                    return false;
                if (cur == prev)
                {
                    agreedVal = cur;
                    return true;
                }
                prev = cur;
            }
            return false;
        }

        private bool TryReadSnapshotRaw(IDdcSession s, Deadline deadline, OpStats stats, out DimmingSnapshot snap)
        {
            snap = null;
            byte r4a, r8c, r78, r79, r3e, r87, r49;
            if (!TryReadRegBound(s, DdcCommandPolicy.REG_STRENGTH, deadline, stats, out r4a) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_ENABLE,   deadline, stats, out r8c) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_GAIN_LO,  deadline, stats, out r78) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_GAIN_HI,  deadline, stats, out r79) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_PARAM2,   deadline, stats, out r3e) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_FLOOR1,   deadline, stats, out r87) ||
                !TryReadRegBound(s, DdcCommandPolicy.REG_FLOOR2,   deadline, stats, out r49))
            {
                return false;
            }

            DimmingState state = DecodeState(r4a, r8c, r78, r79, r3e, r87, r49);
            snap = new DimmingSnapshot(state, s.GpuVendor, s.Connector, r4a, r8c, r78, r79, r3e, r87, r49);
            return true;
        }

        public bool TryReadSnapshot(IDdcSession s, Deadline deadline, OpStats stats, out DimmingSnapshot snap)
        {
            if (!TryReadSnapshotRaw(s, deadline, stats, out snap))
                return false;

            // If a single 1-in-1,400 MT9800 VSync ISR bank-switch glitch produced an inconsistent
            // Unknown snapshot (e.g. 4A=2E), re-read once cleanly (0 ms overhead in healthy reads).
            if (snap.State == DimmingState.Unknown && !deadline.Expired)
            {
                DimmingSnapshot retrySnap;
                if (TryReadSnapshotRaw(s, deadline, stats, out retrySnap) && retrySnap.State != DimmingState.Unknown)
                {
                    snap = retrySnap;
                }
            }
            return true;
        }

        public DimmingSnapshot ReadSnapshot(IDdcSession s, Deadline deadline, OpStats stats)
        {
            DimmingSnapshot snap;
            if (!TryReadSnapshot(s, deadline, stats, out snap))
                throw new DdcTimeoutException("Timed out reading Xiaomi G Pro 27i SC2E status registers.");
            return snap;
        }

        public DimmingSnapshot WarmStatus(IDdcSession s, Deadline deadline, OpStats stats)
        {
            // Strictly read-only warm-up: verifies & caches firmware gate + masked-register
            // preserved bits silently on startup/wake so the user's very first toggle is fast.
            if (cachedGate == null || !cachedGate.Passed)
            {
                FirmwareGateResult gate = EvaluateFirmwareGate(s, deadline, stats);
                if (gate.Passed)
                    cachedGate = gate;
            }

            DimmingSnapshot snap = ReadSnapshot(s, deadline, stats);

            if (!deadline.Expired)
            {
                uint[] maskedAddrs = new uint[]
                {
                    DdcCommandPolicy.REG_ENABLE,
                    DdcCommandPolicy.REG_GAIN_LO,
                    DdcCommandPolicy.REG_PARAM2
                };
                int[] maskedIdx = new int[] { 1, 2, 4 };
                byte[] preVals = new byte[] { snap.R8C, snap.R78, snap.R3E };
                byte[] masks = new byte[] { 0xBF, 0x0F, 0xF0 };

                for (int k = 0; k < maskedIdx.Length && !deadline.Expired; k++)
                {
                    int idx = maskedIdx[k];
                    if (hasConfirmedPreserved[idx]) continue;
                    byte confirmed;
                    if (TryReadRegConsensus(s, maskedAddrs[k], preVals[k], deadline, stats, out confirmed))
                    {
                        hasConfirmedPreserved[idx] = true;
                        confirmedPreservedBits[idx] = (byte)(confirmed & masks[k]);
                    }
                }

                if (!deadline.Expired)
                {
                    if (!hasConfirmed42cPreserved)
                    {
                        byte raw42c, conf42c;
                        if (TryReadRegBound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats, out raw42c) &&
                            TryReadRegConsensus(s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats, out conf42c))
                        {
                            hasConfirmed42cPreserved = true;
                            confirmed42cPreservedBits = (byte)(conf42c & 0xFB);
                            snap = snap.WithBacklightInfo(conf42c, 0);
                            if (snap.State == DimmingState.Off && (conf42c & 0x04) == 0 && LoadPwmHandoffState())
                                SavePwmHandoffState(false);
                        }
                    }
                    else if (LoadPwmHandoffState())
                    {
                        byte raw42c;
                        if (TryReadRegBound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats, out raw42c))
                        {
                            snap = snap.WithBacklightInfo(raw42c, 0);
                            if (snap.State == DimmingState.Off && (raw42c & 0x04) == 0)
                                SavePwmHandoffState(false);
                        }
                    }
                }
            }

            return snap;
        }

        public DimmingSnapshot SetMode(IDdcSession s, DimmingState target, Deadline deadline, OpStats stats)
        {
            return SetModeInternal(s, target, null, deadline, stats);
        }

        private DimmingSnapshot SetModeInternal(
            IDdcSession s, DimmingState target, DimmingSnapshot preReadOrNull, Deadline deadline, OpStats stats)
        {
            byte strength;
            bool enable;
            byte gainNibble;
            byte param2;
            byte floor;

            switch (target)
            {
                case DimmingState.Off:
                    strength = 0x00; enable = false; gainNibble = 0x00; param2 = 0x00; floor = 0xF5;
                    break;
                case DimmingState.Low:
                    strength = 0xFF; enable = true;  gainNibble = 0x80; param2 = 0x01; floor = 0xF5;
                    break;
                case DimmingState.Medium:
                    strength = 0xFF; enable = true;  gainNibble = 0xB0; param2 = 0x06; floor = 0x00;
                    break;
                case DimmingState.High:
                    strength = 0xFF; enable = true;  gainNibble = 0xF0; param2 = 0x08; floor = 0x00;
                    break;
                default:
                    throw new ArgumentException("Unsupported dimming mode: " + target);
            }

            // 1. Evaluate firmware gate before any write (cached per session once passed)
            if (cachedGate == null || !cachedGate.Passed)
            {
                cachedGate = EvaluateFirmwareGate(s, deadline, stats);
            }
            if (!cachedGate.Passed)
            {
                if (cachedGate.TimedOut)
                    throw new DdcTimeoutException(cachedGate.Reason);
                throw new FirmwareNotVerifiedException(cachedGate.Reason, cachedGate);
            }

            // 2. Bound-read all 7 pre-state registers (reuse snapshot if Toggle already measured it)
            DimmingSnapshot pre = preReadOrNull ?? ReadSnapshot(s, deadline, stats);

            // Unified 9-slot register table:
            //   0..6 = SC2E Local Dimming registers (4A, 8C, 78, 79, 3E, 87, 49)
            //   7    = SC2E_4B [Global Strength] (only populated on OSD-Off -> On handoff)
            //   8    = RIU 0x042C bit 2 GPIO (only populated on OSD-Off <-> On handoff)
            uint[] addrs = new uint[]
            {
                DdcCommandPolicy.REG_STRENGTH,
                DdcCommandPolicy.REG_ENABLE,
                DdcCommandPolicy.REG_GAIN_LO,
                DdcCommandPolicy.REG_GAIN_HI,
                DdcCommandPolicy.REG_PARAM2,
                DdcCommandPolicy.REG_FLOOR1,
                DdcCommandPolicy.REG_FLOOR2,
                DdcCommandPolicy.REG_GLOBAL_STRENGTH,
                DdcCommandPolicy.REG_BL_MODE_GPIO
            };

            byte[] preVals = new byte[] { pre.R4A, pre.R8C, pre.R78, pre.R79, pre.R3E, pre.R87, pre.R49, 0, 0 };
            byte[] tgtVals = new byte[]
            {
                strength,
                enable ? (byte)(preVals[1] | 0x40) : (byte)(preVals[1] & 0xBF),
                (byte)((preVals[2] & 0x0F) | gainNibble),
                (byte)(preVals[3] & 0xFE),
                (byte)((preVals[4] & 0xF0) | param2),
                floor,
                floor,
                0,
                0
            };

            // 2b. VSync ISR bank-race consensus guard for every masked RMW register we plan to write:
            //     Confirm pre-read preserved bits via 2 agreeing bound reads BEFORE writing so a
            //     1-in-1,400 MT9800 ReadRegByte ISR bank switch can never corrupt unrelated bits.
            //     If preserved bits already match an earlier confirmed read in this session, that
            //     time-separated agreement already proves no transient ISR glitch occurred.
            int[] maskedIndices = new int[] { 1, 2, 3, 4 };
            byte[] preservedMasks = new byte[] { 0xBF, 0x0F, 0xFE, 0xF0 };
            for (int k = 0; k < maskedIndices.Length; k++)
            {
                int idx = maskedIndices[k];
                if (preVals[idx] == tgtVals[idx]) continue;

                byte curPreserved = (byte)(preVals[idx] & preservedMasks[k]);
                if (hasConfirmedPreserved[idx] && confirmedPreservedBits[idx] == curPreserved)
                    continue;

                byte confirmed;
                if (!TryReadRegConsensus(s, addrs[idx], preVals[idx], deadline, stats, out confirmed))
                    throw new DdcTimeoutException(string.Format("Timed out confirming masked pre-read consensus for 0x{0:X8}.", addrs[idx]));

                preVals[idx] = confirmed;
                hasConfirmedPreserved[idx] = true;
                confirmedPreservedBits[idx] = (byte)(confirmed & preservedMasks[k]);
                if (idx == 1) tgtVals[1] = enable ? (byte)(confirmed | 0x40) : (byte)(confirmed & 0xBF);
                else if (idx == 2) tgtVals[2] = (byte)((confirmed & 0x0F) | gainNibble);
                else if (idx == 3) tgtVals[3] = (byte)(confirmed & 0xFE);
                else if (idx == 4) tgtVals[4] = (byte)((confirmed & 0xF0) | param2);
            }

            // 2c. OSD-Off backlight mode handoff (RIU 0x042C bit 2 + SC2E_4B [Global Strength]):
            //     Folded straight into our 3-stage pipeline so OSD-Off toggles run almost as fast as OSD-On
            //     and participate in exact reverse-order rollback:
            //       - OSD-Off -> On: sync SC2E_4B in Stage 1 (verified before bit 2 flips!), flip 0x042C bit 2 -> 1 in Stage 2.
            //       - On -> Off (when enteredLdFromPwmMode): restore 0x042C bit 2 -> 0 in Stage 3 (after LD is verified Off).
            //       - OSD-On (0x042C bit 2 == 1 already): neither register is written.
            bool willEnterLdFromPwm = false;
            bool willExitLdToPwm = false;

            if (target != DimmingState.Off)
            {
                byte raw42c;
                if (!TryReadRegBound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats, out raw42c))
                    throw new DdcTimeoutException("Timed out reading backlight mode GPIO (RIU 0x042C).");

                if ((raw42c & 0x04) == 0)
                {
                    byte confirmed42c = raw42c;
                    byte curPreserved42c = (byte)(raw42c & 0xFB);
                    if (!hasConfirmed42cPreserved || confirmed42cPreservedBits != curPreserved42c)
                    {
                        if (!TryReadRegConsensus(s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats, out confirmed42c))
                            throw new DdcTimeoutException("Timed out confirming backlight mode GPIO consensus (RIU 0x042C).");
                        hasConfirmed42cPreserved = true;
                        confirmed42cPreservedBits = (byte)(confirmed42c & 0xFB);
                    }

                    if ((confirmed42c & 0x04) == 0)
                    {
                        bool isHdrActive = isHdrActiveProvider != null && isHdrActiveProvider();
                        byte target4b;
                        if (isHdrActive)
                        {
                            // In HDR mode the panel locks backlight to 100% peak luminance (0xFF);
                            // VCP 0x10 still reports the user's SDR OSD brightness and must never dim HDR.
                            target4b = 0xFF;
                        }
                        else
                        {
                            // VCP 0x10 read also acts as a free buffer prime (NotifyVcpPrimed)
                            ushort maxBri, curBri;
                            if (!TryReadVcp(s, 0x10, deadline, stats, out maxBri, out curBri))
                                throw new DdcTimeoutException("Timed out reading VCP 0x10 brightness before enabling Local Dimming.");

                            int brightnessPct = (maxBri > 0 && maxBri != 100)
                                ? (int)(((long)curBri * 100L + (maxBri / 2)) / maxBri)
                                : (int)curBri;
                            target4b = DdcCommandPolicy.ComputeLdGlobalStrength(brightnessPct);
                        }

                        byte pre4b;
                        if (!TryReadRegBound(s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats, out pre4b))
                            throw new DdcTimeoutException("Timed out reading SC2E_4B global strength.");

                        preVals[7] = pre4b;
                        tgtVals[7] = target4b;
                        preVals[8] = confirmed42c;
                        tgtVals[8] = (byte)(confirmed42c | 0x04);
                        willEnterLdFromPwm = true;
                    }
                }
                else if (LoadPwmHandoffState())
                {
                    // Already in LD-SPI mode from an earlier OSD-Off handoff: keep SC2E_4B at 0xFF in HDR,
                    // or synced to VCP 0x10 in SDR if the user changed OSD brightness between mode switches.
                    bool isHdrActive = isHdrActiveProvider != null && isHdrActiveProvider();
                    byte pre4b;
                    if (isHdrActive)
                    {
                        if (TryReadRegBound(s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats, out pre4b))
                        {
                            preVals[7] = pre4b;
                            tgtVals[7] = 0xFF;
                        }
                    }
                    else
                    {
                        ushort maxBri, curBri;
                        if (TryReadVcp(s, 0x10, deadline, stats, out maxBri, out curBri) &&
                            TryReadRegBound(s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats, out pre4b))
                        {
                            int brightnessPct = (maxBri > 0 && maxBri != 100)
                                ? (int)(((long)curBri * 100L + (maxBri / 2)) / maxBri)
                                : (int)curBri;
                            byte target4b = DdcCommandPolicy.ComputeLdGlobalStrength(brightnessPct);
                            preVals[7] = pre4b;
                            tgtVals[7] = target4b;
                        }
                    }
                }
            }
            else if (LoadPwmHandoffState())
            {
                byte raw42c;
                if (!TryReadRegBound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats, out raw42c))
                    throw new DdcTimeoutException("Timed out reading backlight mode GPIO (RIU 0x042C) while returning to Off.");

                if ((raw42c & 0x04) != 0)
                {
                    byte confirmed42c = raw42c;
                    byte curPreserved42c = (byte)(raw42c & 0xFB);
                    if (!hasConfirmed42cPreserved || confirmed42cPreservedBits != curPreserved42c)
                    {
                        if (!TryReadRegConsensus(s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats, out confirmed42c))
                            throw new DdcTimeoutException("Timed out confirming backlight mode GPIO consensus (RIU 0x042C).");
                        hasConfirmed42cPreserved = true;
                        confirmed42cPreservedBits = (byte)(confirmed42c & 0xFB);
                    }

                    if ((confirmed42c & 0x04) != 0)
                    {
                        preVals[8] = confirmed42c;
                        tgtVals[8] = (byte)(confirmed42c & 0xFB);
                        willExitLdToPwm = true;
                    }
                }
                else
                {
                    SavePwmHandoffState(false);
                }
            }

            // Pre-validate every intended write against DdcCommandPolicy BEFORE touching hardware
            var writeReqs = new byte[9][];
            for (int i = 0; i < addrs.Length; i++)
            {
                if (preVals[i] != tgtVals[i])
                {
                    DdcCommandPolicy.CheckWrite(addrs[i], tgtVals[i], preVals[i]);
                    writeReqs[i] = DdcFrames.BuildRegWritePayload(addrs[i], tgtVals[i]);
                    DdcCommandPolicy.CheckPayload(writeReqs[i]);
                }
            }

            // 3. Apply changed registers in strict glitch-free hardware stages with verified barriers:
            //    Never let Enable=ON see Gain=0/Param2=0, never let 0x042C bit 2=1 see stale SC2E_4B,
            //    and never let Floor=0x00 see Enable=OFF/Gain=0, even if a DP AUX write silently drops!
            //      Indices: 0=4A, 1=8C, 2=78, 3=79, 4=3E, 5=87, 6=49, 7=SC2E_4B, 8=RIU_042C
            bool floorLowering = (preVals[5] != tgtVals[5] && tgtVals[5] == 0x00) ||
                                 (preVals[6] != tgtVals[6] && tgtVals[6] == 0x00);
            bool floorRaising  = (preVals[5] != tgtVals[5] && tgtVals[5] == 0xF5) ||
                                 (preVals[6] != tgtVals[6] && tgtVals[6] == 0xF5);

            int[][] stageTemplates;
            if (target == DimmingState.Off || floorRaising)
            {
                stageTemplates = new int[][]
                {
                    new int[] { 5, 6 },           // Stage 1: Raise Floor to 0xF5 first (safe bright floor)
                    new int[] { 1, 0 },           // Stage 2: Disable Enable/Strength (no-op for High->Low)
                    new int[] { 7, 2, 3, 4, 8 }   // Stage 3: Sync SC2E_4B (for High/Med->Low) + Gain/Param2 + restore 0x042C bit 2 -> 0
                };
            }
            else if (floorLowering)
            {
                stageTemplates = new int[][]
                {
                    new int[] { 7, 2, 3, 4 },     // Stage 1: Sync SC2E_4B + Gain/Param2 while 0x042C=PWM / LD OFF
                    new int[] { 8 },              // Stage 2: Flip 0x042C bit 2 -> 1 and verify BEFORE enabling LD
                    new int[] { 0, 1 },           // Stage 3: Enable Strength & LD bit while 0x042C=1 & Floor=0xF5
                    new int[] { 5, 6 }            // Stage 4: Lower Floor to 0x00 only after Stage 3 is verified!
                };
            }
            else
            {
                // Off->Low or Medium<->High (Floor unchanged): sync SC2E_4B/Gain/Param2 -> 0x042C -> Enable
                stageTemplates = new int[][]
                {
                    new int[] { 7, 2, 3, 4 },
                    new int[] { 8 },
                    new int[] { 0, 1 },
                    new int[] { 5, 6 }
                };
            }

            byte[] verifiedVals = new byte[9];
            Array.Copy(preVals, verifiedVals, 9);
            var attemptedIndices = new List<int>();

            for (int st = 0; st < stageTemplates.Length; st++)
            {
                var stageChanged = new List<int>();
                for (int k = 0; k < stageTemplates[st].Length; k++)
                {
                    int idx = stageTemplates[st][k];
                    if (writeReqs[idx] != null)
                        stageChanged.Add(idx);
                }
                if (stageChanged.Count == 0) continue;

                // Send this tiny stage (at most 2-4 registers) with clean 12ms DDC/CI settle gap,
                // then verify every register in this stage BEFORE advancing to the next hardware stage.
                for (int c = 0; c < stageChanged.Count && !deadline.Expired; c++)
                {
                    int idx = stageChanged[c];
                    attemptedIndices.Add(idx);
                    if (!s.WriteDdcPayload(writeReqs[idx]))
                    {
                        primer.NotifyTransportFault();
                        stats.WriteRetries++;
                    }
                    sleep(12);
                }

                for (int c = 0; c < stageChanged.Count; c++)
                {
                    int i = stageChanged[c];
                    byte readBack;
                    bool ok = !deadline.Expired &&
                              TryReadRegBound(s, addrs[i], deadline, stats, out readBack) &&
                              readBack == tgtVals[i];

                    if (!ok && !deadline.Expired)
                    {
                        stats.WriteRetries++;
                        ok = TryWriteRegVerified(s, addrs[i], tgtVals[i], preVals[i], deadline, stats);
                    }

                    if (!ok)
                    {
                        // 4. Best-effort rollback within a dedicated rollback deadline (#6, #7 — error path ONLY):
                        //    Restore every attempted register (including SC2E_4B & RIU 0x042C if touched)
                        //    in exact reverse stage order back to preVals[idx], preserving live masked bits.
                        var rbDeadline = new Deadline(RollbackBudgetMs);
                        bool allRolledBack = true;
                        bool touched42c = false;
                        bool rolledBack42c = true;
                        for (int m = attemptedIndices.Count - 1; m >= 0; m--)
                        {
                            int idx = attemptedIndices[m];
                            if (idx == 8) touched42c = true;
                            if (rbDeadline.Expired)
                            {
                                allRolledBack = false;
                                if (idx == 8) rolledBack42c = false;
                                continue;
                            }
                            int sliceMs = Math.Max(15, rbDeadline.RemainingMs / (m + 1));
                            var regRbDeadline = new Deadline(sliceMs);
                            bool regRestored = false;
                            try
                            {
                                byte curVal;
                                if (TryReadRegBound(s, addrs[idx], regRbDeadline, stats, out curVal))
                                {
                                    byte mask = DdcCommandPolicy.GetControlledBitMask(addrs[idx]);
                                    byte restoreVal = (byte)((curVal & ~mask) | (preVals[idx] & mask));
                                    if (curVal == restoreVal)
                                        regRestored = true;
                                    else
                                        regRestored = TryWriteRegVerified(s, addrs[idx], restoreVal, curVal, regRbDeadline, stats);
                                }
                            }
                            catch (PolicyViolationException)
                            {
                                regRestored = false;
                            }
                            if (!regRestored)
                            {
                                allRolledBack = false;
                                if (idx == 8) rolledBack42c = false;
                            }
                        }

                        // If Stage 2 flipped RIU 0x042C bit 2 -> 1 and rollback failed to restore it,
                        // persist pwm_handoff.flag so a later Off call still restores Global-PWM (#6).
                        if (willEnterLdFromPwm && touched42c && !rolledBack42c)
                            SavePwmHandoffState(true);

                        // Measure actual resulting hardware state if link is still alive
                        DimmingSnapshot measured;
                        var measDeadline = new Deadline(PostRollbackMeasureBudgetMs);
                        if (TryReadSnapshot(s, measDeadline, stats, out measured))
                        {
                            if (allRolledBack && pre.State != DimmingState.Unknown && measured.State == pre.State)
                            {
                                throw new DdcTimeoutException(string.Format(
                                    "Write failed on 0x{0:X8}; rolled back cleanly to {1} [{2}].",
                                    addrs[i], measured.State, measured.FormatRegisters()));
                            }
                            // Never silently return success if SC2E_4B (idx 7) or RIU 0x042C (idx 8) failed (#6).
                            if (i < 7 && writeReqs[7] == null && writeReqs[8] == null &&
                                !willEnterLdFromPwm && !willExitLdToPwm && measured.State == target)
                            {
                                return measured;
                            }
                            throw new PartialStateException(string.Format(
                                "Write failed on 0x{0:X8} and rollback left partial state ({1}) [{2}].",
                                addrs[i], measured.State, measured.FormatRegisters()), measured);
                        }

                        throw new PartialStateException(string.Format(
                            "Write failed on 0x{0:X8} and monitor became unreachable during rollback/verification.",
                            addrs[i]), null);
                    }

                    verifiedVals[i] = tgtVals[i];
                }
            }

            if (willEnterLdFromPwm) SavePwmHandoffState(true);
            else if (willExitLdToPwm) SavePwmHandoffState(false);

            // Return strictly verified/measured values (never unverified targets)
            DimmingState verifiedState = DecodeState(
                verifiedVals[0], verifiedVals[1], verifiedVals[2], verifiedVals[3],
                verifiedVals[4], verifiedVals[5], verifiedVals[6]);

            return new DimmingSnapshot(
                verifiedState, s.GpuVendor, s.Connector,
                verifiedVals[0], verifiedVals[1], verifiedVals[2], verifiedVals[3],
                verifiedVals[4], verifiedVals[5], verifiedVals[6]);
        }

        public DimmingSnapshot Toggle(IDdcSession s, DimmingState onTarget, Deadline deadline, OpStats stats)
        {
            if (onTarget != DimmingState.High && onTarget != DimmingState.Medium && onTarget != DimmingState.Low)
                onTarget = DimmingState.High;

            // Evaluate gate before pre-read if uncached so read-only refusal happens fast with zero wasted reads
            if (cachedGate == null || !cachedGate.Passed)
            {
                cachedGate = EvaluateFirmwareGate(s, deadline, stats);
            }
            if (!cachedGate.Passed)
            {
                if (cachedGate.TimedOut)
                    throw new DdcTimeoutException(cachedGate.Reason);
                throw new FirmwareNotVerifiedException(cachedGate.Reason, cachedGate);
            }

            // Read all 7 registers ONCE and pass straight into SetModeInternal (eliminates duplicate 4A/8C reads)
            DimmingSnapshot pre = ReadSnapshot(s, deadline, stats);
            bool currentlyOn = (pre.R4A != 0x00) && ((pre.R8C & 0x40) != 0);
            return SetModeInternal(s, currentlyOn ? DimmingState.Off : onTarget, pre, deadline, stats);
        }
    }

    // =========================================================================
    // Persistent Session Manager (Fixes M5, part of H3/H4/M2)
    // =========================================================================
    internal sealed class SessionManager : IDisposable
    {
        public const int BusMutexWaitMs = 10000; // Must exceed DefaultSetDeadlineMs (8500ms)
        public const int MaxConsecutiveTransportFailures = 3;

        private readonly object sync = new object();
        private readonly Func<IDdcSession> sessionFactory;
        private readonly Func<bool, DimmingEngine> engineFactory;
        private readonly bool useCrossProcessMutex;
        private readonly DiagnosticsLog log;

        private IDdcSession activeSession;
        private DimmingEngine activeEngine;
        private bool allowUnknownFirmware;
        private int consecutiveTransportFailures;
        private bool disposed;

        public int SessionOpenCount { get; private set; }
        public FirmwareGateResult LastGateResult { get; private set; }

        public SessionManager(
            Func<IDdcSession> sessionFactory,
            Func<bool, DimmingEngine> engineFactory,
            bool useCrossProcessMutex,
            DiagnosticsLog log)
        {
            this.sessionFactory = sessionFactory;
            this.engineFactory = engineFactory;
            this.useCrossProcessMutex = useCrossProcessMutex;
            this.log = log;
        }

        public void SetAllowUnknownFirmware(bool allow)
        {
            lock (sync)
            {
                if (allowUnknownFirmware == allow) return;
                allowUnknownFirmware = allow;
                CloseSessionLocked("allow_unknown_firmware changed to " + allow);
            }
        }

        public void Invalidate(string reason)
        {
            lock (sync)
            {
                CloseSessionLocked(reason ?? "manual invalidation");
            }
        }

        private void CloseSessionLocked(string reason)
        {
            if (activeSession != null)
            {
                if (log != null) log.Info("Closing DDC session (" + reason + ").");
                try { activeSession.Dispose(); } catch { }
                activeSession = null;
            }
            activeEngine = null;
            consecutiveTransportFailures = 0;
        }

        private void EnsureSessionLocked()
        {
            if (disposed)
                throw new ObjectDisposedException("SessionManager");

            if (activeSession == null)
            {
                activeSession = sessionFactory();
                activeEngine = engineFactory(allowUnknownFirmware);
                SessionOpenCount++;
                consecutiveTransportFailures = 0;
                if (log != null)
                {
                    log.Info(string.Format("Opened DDC session #{0}: {1} ({2}).",
                        SessionOpenCount, activeSession.GpuVendor, activeSession.Connector));
                }
            }
        }

        private OperationResult Execute(string opName, int deadlineMs, Func<IDdcSession, DimmingEngine, Deadline, OpStats, DimmingSnapshot> body)
        {
            var stats = new OpStats();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string vendor = "";
            string conn = "";
            FirmwareGateResult gate = null;

            lock (sync)
            {
                Mutex busMutex = null;
                bool acquired = false;
                try
                {
                    if (useCrossProcessMutex)
                    {
                        bool createdNew;
                        busMutex = DdcMutexFactory.OpenOrCreateCurrentUserMutex(
                            @"Local\XiaomiGPro27iDdcBusLock_v2", false, out createdNew);
                        try { acquired = busMutex.WaitOne(BusMutexWaitMs); }
                        catch (AbandonedMutexException) { acquired = true; }
                        if (!acquired)
                            throw new DdcTimeoutException("Timed out waiting for monitor DDC/CI bus mutex.");
                    }

                    EnsureSessionLocked();
                    vendor = activeSession.GpuVendor;
                    conn = activeSession.Connector;

                    var deadline = new Deadline(deadlineMs);
                    DimmingSnapshot snap = body(activeSession, activeEngine, deadline, stats);

                    gate = activeEngine.CachedGate;
                    if (gate != null) LastGateResult = gate;
                    consecutiveTransportFailures = 0;

                    sw.Stop();
                    stats.ElapsedMs = sw.ElapsedMilliseconds;
                    OperationResult okRes = OperationResult.Ok(snap, gate, stats);
                    if (log != null) log.LogOperationResult(opName, okRes);
                    return okRes;
                }
                catch (Exception ex)
                {
                    if (activeEngine != null && activeEngine.CachedGate != null)
                    {
                        gate = activeEngine.CachedGate;
                        LastGateResult = gate;
                    }

                    if (ex is MonitorNotFoundException)
                    {
                        CloseSessionLocked("monitor not found");
                    }
                    else if (ex is DdcTimeoutException || ex is DdcProtocolException || ex is PartialStateException)
                    {
                        consecutiveTransportFailures++;
                        if (consecutiveTransportFailures >= MaxConsecutiveTransportFailures)
                        {
                            CloseSessionLocked("3 consecutive transport failures");
                        }
                    }

                    sw.Stop();
                    stats.ElapsedMs = sw.ElapsedMilliseconds;
                    OperationResult errRes = OperationResult.FromException(ex, vendor, conn, gate, stats);
                    if (log != null) log.LogOperationResult(opName, errRes);
                    return errRes;
                }
                finally
                {
                    if (busMutex != null)
                    {
                        if (acquired) { try { busMutex.ReleaseMutex(); } catch { } }
                        busMutex.Dispose();
                    }
                }
            }
        }

        public OperationResult GetStatus()
        {
            return Execute("status", DimmingEngine.DefaultStatusDeadlineMs,
                (s, eng, dl, st) => eng.ReadSnapshot(s, dl, st));
        }

        public OperationResult WarmStatus()
        {
            return Execute("warm-status", DimmingEngine.DefaultSetDeadlineMs,
                (s, eng, dl, st) => eng.WarmStatus(s, dl, st));
        }

        public OperationResult SetMode(DimmingState mode)
        {
            return Execute("set:" + mode, DimmingEngine.DefaultSetDeadlineMs,
                (s, eng, dl, st) => eng.SetMode(s, mode, dl, st));
        }

        public OperationResult Toggle(DimmingState onTarget)
        {
            return Execute("toggle:" + onTarget, DimmingEngine.DefaultSetDeadlineMs,
                (s, eng, dl, st) => eng.Toggle(s, onTarget, dl, st));
        }

        public OperationResult ProbeReadOnly()
        {
            FirmwareGateResult probedGate = null;
            OperationResult res = Execute("probe", DimmingEngine.DefaultSetDeadlineMs, (s, eng, dl, st) =>
            {
                probedGate = eng.EvaluateFirmwareGate(s, dl, st);
                LastGateResult = probedGate;
                DimmingSnapshot snap = eng.ReadSnapshot(s, dl, st);
                byte blGpio, blStr;
                if (!dl.Expired &&
                    eng.TryReadRegBound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, dl, st, out blGpio) &&
                    eng.TryReadRegBound(s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, dl, st, out blStr))
                {
                    snap = snap.WithBacklightInfo(blGpio, blStr);
                }
                return snap;
            });
            if (probedGate != null && res.GateResult == null)
            {
                return new OperationResult(
                    res.Success, res.State, res.Snapshot, probedGate,
                    res.ErrorKind, res.ShortReason, res.Message,
                    res.GpuVendor, res.Connector, res.Stats);
            }
            return res;
        }

        public void RefreshPwmHandoffState()
        {
            if (Monitor.TryEnter(sync, 250))
            {
                try
                {
                    if (activeEngine != null) activeEngine.ReloadPwmHandoffState();
                }
                finally { Monitor.Exit(sync); }
            }
        }

        public void Dispose()
        {
            TryDisposeNonBlocking(-1);
        }

        public void TryDisposeNonBlocking(int timeoutMs)
        {
            bool locked = (timeoutMs < 0) ? true : false;
            if (timeoutMs < 0) Monitor.Enter(sync);
            else locked = Monitor.TryEnter(sync, timeoutMs);
            if (!locked)
            {
                disposed = true;
                return;
            }
            try
            {
                if (disposed) return;
                disposed = true;
                CloseSessionLocked("shutdown");
            }
            finally
            {
                Monitor.Exit(sync);
            }
        }
    }

    // =========================================================================
    // Unified Xiaomi G Pro 27i SC2E Local Dimming Controller (AMD + NVIDIA + Intel)
    // =========================================================================
    public static class XiaomiMonitorController
    {
        public static readonly DiagnosticsLog Log = DiagnosticsLog.CreateDefault();

        private static string GetPwmHandoffStatePath()
        {
            try
            {
                string dir = Path.GetDirectoryName(AppSettings.ConfigPath);
                if (!string.IsNullOrEmpty(dir))
                    return Path.Combine(dir, "pwm_handoff.flag");
            }
            catch { }
            return null;
        }

        private static readonly SessionManager Manager = new SessionManager(
            OpenBestSession,
            allowUnknown => new DimmingEngine(
                new AdaptiveProbeOrPrimeBufferPrimer(),
                KnownFirmware.VerifiedProfiles,
                allowUnknown,
                null,
                GetPwmHandoffStatePath(),
                null,
                WindowsHdrDetector.IsHdrActiveOnSupportedMonitor),
            true,
            Log);

        private static IDdcSession OpenBestSession()
        {
            string amdDiag, nvDiag, intelDiag;

            IDdcSession session = AmdAdlSession.TryOpen(out amdDiag);
            if (session != null) return session;

            session = NvidiaNvapiSession.TryOpen(out nvDiag);
            if (session != null) return session;

            session = IntelIgclSession.TryOpen(out intelDiag);
            if (session != null) return session;

            throw new MonitorNotFoundException(
                "Xiaomi/Redmi G Pro 27i (XMI27B2 / XMIB015) not found. Supported: AMD (ADL), NVIDIA (NVAPI), and Intel (IGCL).\n"
                + amdDiag + "\n" + nvDiag + "\n" + intelDiag);
        }

        public static void SetAllowUnknownFirmware(bool allow)
        {
            Manager.SetAllowUnknownFirmware(allow);
        }

        public static bool HasActivePwmHandoff()
        {
            return DimmingEngine.IsPwmHandoffFileActive(GetPwmHandoffStatePath(), null);
        }

        public static void InvalidateSession(string reason)
        {
            // Clear pwm_handoff.flag only on real sleep/power resets where the monitor MCU reloads OSD state.
            // Keep it across DisplaySettingsChanged (HDR <-> SDR) because Xiaomi/Redmi firmware leaves
            // RIU 0x042C bit 2 stuck at 1 (LD-SPI) when exiting HDR with OSD LD = Off.
            if (string.Equals(reason, "PowerModes.Resume", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reason, "DisplayPoweredOn", StringComparison.OrdinalIgnoreCase))
            {
                ClearPwmHandoffStateFile();
            }
            Manager.Invalidate(reason);
        }

        public static void ClearPwmHandoffIfNativeOsdOn()
        {
            ClearPwmHandoffStateFile();
            Manager.RefreshPwmHandoffState();
        }

        private static void ClearPwmHandoffStateFile()
        {
            try
            {
                string path = GetPwmHandoffStatePath();
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        public static FirmwareGateResult LastGateResult
        {
            get { return Manager.LastGateResult; }
        }

        public static void Shutdown()
        {
            Manager.Dispose();
        }

        public static void ShutdownNonBlocking(int timeoutMs)
        {
            Manager.TryDisposeNonBlocking(timeoutMs);
        }

        public static OperationResult GetStatusResult() { return Manager.GetStatus(); }
        public static OperationResult WarmStatusResult() { return Manager.WarmStatus(); }
        public static OperationResult SetModeResult(DimmingState mode) { return Manager.SetMode(mode); }
        public static OperationResult ToggleResult(DimmingState onTarget) { return Manager.Toggle(onTarget); }
        public static OperationResult ProbeResult() { return Manager.ProbeReadOnly(); }

        public static DimmingSnapshot GetStatus()
        {
            OperationResult res = Manager.GetStatus();
            if (!res.Success) throw new Exception(res.Message);
            return res.Snapshot;
        }

        public static DimmingSnapshot SetMode(DimmingState mode)
        {
            OperationResult res = Manager.SetMode(mode);
            if (!res.Success) throw new Exception(res.Message);
            return res.Snapshot;
        }

        public static DimmingSnapshot Toggle(DimmingState onTarget)
        {
            OperationResult res = Manager.Toggle(onTarget);
            if (!res.Success) throw new Exception(res.Message);
            return res.Snapshot;
        }
    }
}
