using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace XiaomiDimming
{
    public enum DimmingState
    {
        Unknown,
        Off,
        Low,
        Medium,
        High
    }

    public struct DimmingSnapshot
    {
        public DimmingState State;
        public string GpuVendor;
        public string Connector;
        public byte R4A, R8C, R78, R79, R3E, R87, R49;

        public string FormatRegisters()
        {
            return string.Format("4A={0:X2} 8C={1:X2} 78={2:X2} 79={3:X2} 3E={4:X2} 87={5:X2} 49={6:X2}",
                R4A, R8C, R78, R79, R3E, R87, R49);
        }
    }

    internal interface IDdcSession : IDisposable
    {
        string GpuVendor { get; }
        string Connector { get; }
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

    internal static class EdidVerifier
    {
        /// <summary>
        /// Strictly verifies the exact VESA EDID header + PNP ID for Xiaomi G Pro 27i (XMI27B2):
        ///   Bytes 0..7 : 00 FF FF FF FF FF FF 00 (standard EDID header)
        ///   Bytes 8..9 : 61 A9 ("XMI" compressed 5-bit ASCII manufacturer ID)
        ///   Bytes 10..11: B2 27 (Product Code 0x27B2 LE -> XMI27B2)
        /// Refusing generic "Mi Monitor" matches ensures we never touch a different Xiaomi monitor model.
        /// </summary>
        public static bool IsXiaomiGPro27i(byte[] edid)
        {
            if (edid == null || edid.Length < 128) return false;
            return edid[0] == 0x00 && edid[1] == 0xFF && edid[2] == 0xFF && edid[3] == 0xFF &&
                   edid[4] == 0xFF && edid[5] == 0xFF && edid[6] == 0xFF && edid[7] == 0x00 &&
                   edid[8] == 0x61 && edid[9] == 0xA9 &&
                   edid[10] == 0xB2 && edid[11] == 0x27;
        }
    }

    internal static class DdcPacketBuilder
    {
        /// <summary>
        /// Builds a complete DDC/CI write frame starting with 0x6E:
        /// [0x6E, 0x51, 0x80|len, payload..., xor_checksum]
        /// </summary>
        public static byte[] BuildFullWriteFrame(byte[] payload)
        {
            byte[] pkt = new byte[payload.Length + 4];
            pkt[0] = 0x6E;
            pkt[1] = 0x51;
            pkt[2] = (byte)(0x80 | payload.Length);
            Array.Copy(payload, 0, pkt, 3, payload.Length);
            byte chk = 0;
            for (int i = 0; i < pkt.Length - 1; i++) chk ^= pkt[i];
            pkt[pkt.Length - 1] = chk;
            return pkt;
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
                        if ((di.iDisplayInfoValue & 1) == 0) continue;

                        var edid = new ADLDisplayEDIDData
                        {
                            iSize = edidStructSize,
                            iFlag = 0,
                            iEDIDSize = 0,
                            iBlockIndex = 0,
                            cEDIDData = new byte[256],
                            iReserved = new int[4]
                        };

                        if (fnEdid(a, di.displayID.iDisplayLogicalIndex, ref edid) == ADL_OK &&
                            EdidVerifier.IsXiaomiGPro27i(edid.cEDIDData))
                        {
                            s.adapterIdx = a;
                            s.dispIdx = di.displayID.iDisplayLogicalIndex;
                            s.Connector = di.iDisplayConnector == 15 ? "DisplayPort"
                                        : (di.iDisplayConnector == 10 ? "HDMI" : ("Port " + di.iDisplayConnector));
                            return s;
                        }
                    }
                }

                diagnostic = "AMD ADL active, but Xiaomi G Pro 27i (EDID XMI27B2) not found on AMD outputs.";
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
            byte[] pkt = DdcPacketBuilder.BuildFullWriteFrame(payload);
            byte[] dummy = new byte[1];
            int zero = 0;
            return fnDdcAccess(adapterIdx, dispIdx, 0, 0, pkt.Length, pkt, ref zero, dummy) == ADL_OK;
        }

        public bool ReadDdcRaw(byte[] recvBuf)
        {
            byte[] readCmd = new byte[] { 0x6F };
            int rLen = recvBuf.Length;
            return fnDdcAccess(adapterIdx, dispIdx, 0, 0, 1, readCmd, ref rLen, recvBuf) == ADL_OK;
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
    // NVIDIA GeForce / RTX Backend (System32\nvapi64.dll - NvAPI_I2CWrite/Read)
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
        private const uint ID_I2CReadEx            = 0x4D7B0709;
        private const uint ID_I2CWriteEx           = 0x283AC65A;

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
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PfnI2CTransferEx(IntPtr hGpu, ref NV_I2C_INFO_V3 i2cInfo, uint[] extra);

        private IntPtr hDll;
        private PfnUnload fnUnload;
        private PfnI2CTransfer fnI2CRead;
        private PfnI2CTransfer fnI2CWrite;
        private PfnI2CTransferEx fnI2CReadEx;
        private PfnI2CTransferEx fnI2CWriteEx;
        private IntPtr hPhysicalGpu;
        private uint displayMask;
        private bool initialized;

        public string GpuVendor { get { return "NVIDIA"; } }
        public string Connector { get; private set; }

        private static T QueryDelegate<T>(PfnQueryInterface qi, uint id) where T : class
        {
            IntPtr p = qi(id);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static NvidiaNvapiSession TryOpen(out string diagnostic)
        {
            diagnostic = null;
            IntPtr h = NativeDllLoader.LoadSystemLibrary("nvapi64.dll");
            if (h == IntPtr.Zero)
            {
                diagnostic = "NVIDIA NVAPI (System32\\nvapi64.dll) not installed.";
                return null;
            }

            var s = new NvidiaNvapiSession { hDll = h };
            try
            {
                IntPtr pQi = NativeDllLoader.GetProcAddress(h, "nvapi_QueryInterface");
                if (pQi == IntPtr.Zero)
                {
                    diagnostic = "nvapi_QueryInterface not found.";
                    s.Dispose();
                    return null;
                }

                var qi = (PfnQueryInterface)Marshal.GetDelegateForFunctionPointer(pQi, typeof(PfnQueryInterface));
                var fnInit = QueryDelegate<PfnInitialize>(qi, ID_Initialize);
                s.fnUnload = QueryDelegate<PfnUnload>(qi, ID_Unload);
                var fnEnumGpus = QueryDelegate<PfnEnumPhysicalGPUs>(qi, ID_EnumPhysicalGPUs);
                var fnActiveOutputs = QueryDelegate<PfnGetActiveOutputs>(qi, ID_GPU_GetActiveOutputs);
                var fnOutputType = QueryDelegate<PfnGetOutputType>(qi, ID_GPU_GetOutputType);
                var fnGetEdid = QueryDelegate<PfnGetEdid>(qi, ID_GPU_GetEDID);
                s.fnI2CRead = QueryDelegate<PfnI2CTransfer>(qi, ID_I2CRead);
                s.fnI2CWrite = QueryDelegate<PfnI2CTransfer>(qi, ID_I2CWrite);
                s.fnI2CReadEx = QueryDelegate<PfnI2CTransferEx>(qi, ID_I2CReadEx);
                s.fnI2CWriteEx = QueryDelegate<PfnI2CTransferEx>(qi, ID_I2CWriteEx);

                if (fnInit == null || fnEnumGpus == null || fnActiveOutputs == null || fnGetEdid == null ||
                    (s.fnI2CWrite == null && s.fnI2CWriteEx == null) ||
                    (s.fnI2CRead == null && s.fnI2CReadEx == null))
                {
                    diagnostic = "Required NVAPI entry points unavailable.";
                    s.Dispose();
                    return null;
                }

                if (fnInit() != NVAPI_OK)
                {
                    diagnostic = "NvAPI_Initialize failed.";
                    s.Dispose();
                    return null;
                }
                s.initialized = true;

                IntPtr[] gpus = new IntPtr[NVAPI_MAX_PHYSICAL_GPUS];
                int gpuCount = 0;
                if (fnEnumGpus(gpus, out gpuCount) != NVAPI_OK || gpuCount <= 0)
                {
                    diagnostic = "No NVIDIA physical GPUs found.";
                    s.Dispose();
                    return null;
                }

                uint edidVer3 = (3u << 16) | (uint)Marshal.SizeOf(typeof(NV_EDID_V3));

                for (int g = 0; g < gpuCount; g++)
                {
                    uint activeMask = 0;
                    if (fnActiveOutputs(gpus[g], out activeMask) != NVAPI_OK || activeMask == 0)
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

                        if (fnGetEdid(gpus[g], mask, ref edid) == NVAPI_OK &&
                            EdidVerifier.IsXiaomiGPro27i(edid.EDID_Data))
                        {
                            s.hPhysicalGpu = gpus[g];
                            s.displayMask = mask;
                            string conn = "Digital";
                            if (edid.EDID_Data[20] >= 0x80)
                            {
                                int iface = edid.EDID_Data[20] & 0x0F;
                                if (iface == 5) conn = "DisplayPort";
                                else if (iface == 2 || iface == 3) conn = "HDMI";
                            }
                            if (conn == "Digital" && fnOutputType != null)
                            {
                                int ot;
                                if (fnOutputType(gpus[g], mask, out ot) == NVAPI_OK && ot == 2) conn = "DP/HDMI";
                            }
                            s.Connector = conn;
                            return s;
                        }
                    }
                }

                diagnostic = "NVIDIA NVAPI active, but Xiaomi G Pro 27i (EDID XMI27B2) not found on active outputs.";
                s.Dispose();
                return null;
            }
            catch (Exception ex)
            {
                diagnostic = "NVIDIA NVAPI error: " + ex.Message;
                s.Dispose();
                return null;
            }
        }

        public bool WriteDdcPayload(byte[] payload)
        {
            byte[] full = DdcPacketBuilder.BuildFullWriteFrame(payload);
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
                    i2cDevAddress = 0x6E,
                    pbI2cRegAddress = pReg,
                    regAddrSize = 1,
                    pbData = pData,
                    cbSize = (uint)dataLen,
                    i2cSpeed = NVAPI_I2C_SPEED_DEPRECATED,
                    i2cSpeedKhz = NVAPI_I2C_SPEED_DEFAULT,
                    portId = 0,
                    bIsPortIdSet = 0
                };

                if (fnI2CWrite != null && fnI2CWrite(hPhysicalGpu, ref info) == NVAPI_OK)
                    return true;

                if (fnI2CWriteEx != null)
                {
                    uint[] extra = new uint[] { 1, 0 };
                    if (fnI2CWriteEx(hPhysicalGpu, ref info, extra) == NVAPI_OK)
                        return true;
                }
                return false;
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
            try
            {
                byte[] addrs = new byte[] { 0x6F, 0x6E };
                for (int i = 0; i < addrs.Length; i++)
                {
                    var info = new NV_I2C_INFO_V3
                    {
                        version = (3u << 16) | (uint)Marshal.SizeOf(typeof(NV_I2C_INFO_V3)),
                        displayMask = displayMask,
                        bIsDDCPort = 1,
                        i2cDevAddress = addrs[i],
                        pbI2cRegAddress = IntPtr.Zero,
                        regAddrSize = 0,
                        pbData = pData,
                        cbSize = (uint)recvBuf.Length,
                        i2cSpeed = NVAPI_I2C_SPEED_DEPRECATED,
                        i2cSpeedKhz = NVAPI_I2C_SPEED_DEFAULT,
                        portId = 0,
                        bIsPortIdSet = 0
                    };

                    bool ok = false;
                    if (fnI2CRead != null && fnI2CRead(hPhysicalGpu, ref info) == NVAPI_OK)
                        ok = true;
                    else if (fnI2CReadEx != null && fnI2CReadEx(hPhysicalGpu, ref info, new uint[] { 1, 0 }) == NVAPI_OK)
                        ok = true;

                    if (ok)
                    {
                        Marshal.Copy(pData, recvBuf, 0, recvBuf.Length);
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(pData);
            }
        }

        public void Dispose()
        {
            if (initialized && fnUnload != null)
            {
                try { fnUnload(); } catch { }
                initialized = false;
            }
            if (hDll != IntPtr.Zero)
            {
                NativeDllLoader.FreeLibrary(hDll);
                hDll = IntPtr.Zero;
            }
        }
    }

    // =========================================================================
    // Unified Xiaomi G Pro 27i SC2E Local Dimming Controller (AMD + NVIDIA)
    // =========================================================================
    public static class XiaomiMonitorController
    {
        // Window-relative SC2E scaler register addresses (firmware adds 0x00102F00)
        private const uint REG_STRENGTH = 0x2E80004A; // 0x00 = Off, 0xFF = Low/Med/High
        private const uint REG_ENABLE   = 0x2E80008C; // bit 6 (0x40): 0 = Off, 1 = On
        private const uint REG_GAIN_LO  = 0x2E800078; // bits 7:4: 0=Off, 8=Low, 11=Med, 15=High
        private const uint REG_GAIN_HI  = 0x2E800079; // bit 0: 0
        private const uint REG_PARAM2   = 0x2E80003E; // bits 3:0: 0=Off, 1=Low, 6=Med, 8=High
        private const uint REG_FLOOR1   = 0x2E800087; // 0xF5 = Off/Low, 0x00 = Med/High
        private const uint REG_FLOOR2   = 0x2E800049; // 0xF5 = Off/Low, 0x00 = Med/High

        // Read-only signature registers (always 0xFF in every LD mode on MT9800 G Pro 27i)
        private const uint REG_SIG_48   = 0x2E800048;
        private const uint REG_SIG_B0   = 0x2E8000B0;

        private static readonly object LocalLock = new object();

        private static IDdcSession OpenBestSession()
        {
            string amdDiag, nvDiag;

            IDdcSession session = AmdAdlSession.TryOpen(out amdDiag);
            if (session != null) return session;

            session = NvidiaNvapiSession.TryOpen(out nvDiag);
            if (session != null) return session;

            throw new Exception("Xiaomi G Pro 27i (XMI27B2) not found.\n" + amdDiag + "\n" + nvDiag);
        }

        private static T WithSession<T>(Func<IDdcSession, T> action)
        {
            lock (LocalLock)
            {
                bool createdNew;
                using (var busMutex = new Mutex(false, @"Local\XiaomiGPro27iDdcBusLock_v2", out createdNew))
                {
                    bool acquired = false;
                    try
                    {
                        try { acquired = busMutex.WaitOne(10000); }
                        catch (AbandonedMutexException) { acquired = true; }
                        if (!acquired) throw new TimeoutException("Timed out waiting for monitor DDC/CI bus.");

                        using (IDdcSession session = OpenBestSession())
                        {
                            return action(session);
                        }
                    }
                    finally
                    {
                        if (acquired)
                        {
                            try { busMutex.ReleaseMutex(); } catch { }
                        }
                    }
                }
            }
        }

        private static byte ReadReg(IDdcSession s, uint addr)
        {
            byte[] payload = new byte[] {
                0xCC, 0xA8,
                (byte)((addr >> 24) & 0xFF), (byte)((addr >> 16) & 0xFF),
                (byte)((addr >> 8) & 0xFF), (byte)(addr & 0xFF)
            };
            byte[] recv = new byte[8];

            for (int attempt = 0; attempt < 16; attempt++)
            {
                bool wok = s.WriteDdcPayload(payload);
                Thread.Sleep(attempt < 4 ? 22 : 35);
                Array.Clear(recv, 0, recv.Length);
                bool rok = wok && s.ReadDdcRaw(recv);
                if (rok && recv[0] == 0x6E && recv[1] == 0x81)
                {
                    byte expectedChk = (byte)(0x6E ^ 0x50 ^ 0x81 ^ recv[2]);
                    if (recv[3] == expectedChk)
                    {
                        Thread.Sleep(15);
                        return recv[2];
                    }
                }
                Thread.Sleep(20);
            }
            throw new Exception(string.Format("DDC/CI ReadReg failed for 0x{0:X8} ({1}).", addr, s.GpuVendor));
        }

        private static void WriteRegVerified(IDdcSession s, uint addr, byte val)
        {
            byte[] payload = new byte[] {
                0xCC, 0xA7,
                (byte)((addr >> 24) & 0xFF), (byte)((addr >> 16) & 0xFF),
                (byte)((addr >> 8) & 0xFF), (byte)(addr & 0xFF),
                val
            };

            for (int attempt = 0; attempt < 12; attempt++)
            {
                bool wok = s.WriteDdcPayload(payload);
                Thread.Sleep(attempt < 4 ? 22 : 35);
                if (wok && ReadReg(s, addr) == val)
                    return;
                Thread.Sleep(20);
            }
            throw new Exception(string.Format("DDC/CI WriteReg failed verification for 0x{0:X8}=0x{1:X2} ({2}).", addr, val, s.GpuVendor));
        }

        private static void WriteIfDifferent(IDdcSession s, uint addr, byte cur, byte target)
        {
            if (cur != target)
                WriteRegVerified(s, addr, target);
        }

        private static void VerifyHardwareSignature(IDdcSession s)
        {
            // Safety guardrail: confirm read-only MT9800 SC2E signature before ever issuing a write.
            byte sig48 = ReadReg(s, REG_SIG_48);
            byte sigB0 = ReadReg(s, REG_SIG_B0);
            if (sig48 != 0xFF || sigB0 != 0xFF)
            {
                throw new Exception(string.Format(
                    "Hardware signature mismatch (SC2E_48=0x{0:X2}, SC2E_B0=0x{1:X2}, expected 0xFF/0xFF). Aborting write for monitor safety.",
                    sig48, sigB0));
            }
        }

        private static DimmingSnapshot ReadSnapshotInternal(IDdcSession s)
        {
            var snap = new DimmingSnapshot
            {
                GpuVendor = s.GpuVendor,
                Connector = s.Connector,
                R4A = ReadReg(s, REG_STRENGTH),
                R8C = ReadReg(s, REG_ENABLE),
                R78 = ReadReg(s, REG_GAIN_LO),
                R79 = ReadReg(s, REG_GAIN_HI),
                R3E = ReadReg(s, REG_PARAM2),
                R87 = ReadReg(s, REG_FLOOR1),
                R49 = ReadReg(s, REG_FLOOR2)
            };

            if (snap.R4A == 0x00 && (snap.R8C & 0x40) == 0)
            {
                snap.State = DimmingState.Off;
            }
            else if (snap.R4A == 0xFF && (snap.R8C & 0x40) != 0)
            {
                int gain = ((snap.R79 & 1) << 4) | (snap.R78 >> 4);
                int p2 = snap.R3E & 0x0F;
                if (gain == 15 && p2 == 8 && snap.R87 == 0x00) snap.State = DimmingState.High;
                else if (gain == 11 && p2 == 6 && snap.R87 == 0x00) snap.State = DimmingState.Medium;
                else if (gain == 8 && p2 == 1 && snap.R87 == 0xF5) snap.State = DimmingState.Low;
                else snap.State = DimmingState.Unknown;
            }
            else
            {
                snap.State = DimmingState.Unknown;
            }
            return snap;
        }

        private static DimmingSnapshot SetModeInternal(IDdcSession s, DimmingState target)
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

            VerifyHardwareSignature(s);

            byte r8c = ReadReg(s, REG_ENABLE);
            byte r78 = ReadReg(s, REG_GAIN_LO);
            byte r79 = ReadReg(s, REG_GAIN_HI);
            byte r3e = ReadReg(s, REG_PARAM2);

            byte t8c = enable ? (byte)(r8c | 0x40) : (byte)(r8c & 0xBF);
            byte t78 = (byte)((r78 & 0x0F) | gainNibble);
            byte t79 = (byte)(r79 & 0xFE);
            byte t3e = (byte)((r3e & 0xF0) | param2);

            WriteRegVerified(s, REG_STRENGTH, strength);
            WriteIfDifferent(s, REG_ENABLE,  r8c, t8c);
            WriteIfDifferent(s, REG_GAIN_LO, r78, t78);
            WriteIfDifferent(s, REG_GAIN_HI, r79, t79);
            WriteIfDifferent(s, REG_PARAM2,  r3e, t3e);
            WriteRegVerified(s, REG_FLOOR1,  floor);
            WriteRegVerified(s, REG_FLOOR2,  floor);

            return new DimmingSnapshot
            {
                State = target,
                GpuVendor = s.GpuVendor,
                Connector = s.Connector,
                R4A = strength,
                R8C = t8c,
                R78 = t78,
                R79 = t79,
                R3E = t3e,
                R87 = floor,
                R49 = floor
            };
        }

        public static DimmingSnapshot GetStatus()
        {
            return WithSession(ReadSnapshotInternal);
        }

        public static DimmingSnapshot SetMode(DimmingState mode)
        {
            return WithSession(s => SetModeInternal(s, mode));
        }

        public static DimmingSnapshot Toggle(DimmingState onTarget)
        {
            if (onTarget != DimmingState.High && onTarget != DimmingState.Medium && onTarget != DimmingState.Low)
                onTarget = DimmingState.High;

            return WithSession(s =>
            {
                byte r4a = ReadReg(s, REG_STRENGTH);
                byte r8c = ReadReg(s, REG_ENABLE);
                bool currentlyOn = (r4a != 0x00) && ((r8c & 0x40) != 0);
                return SetModeInternal(s, currentlyOn ? DimmingState.Off : onTarget);
            });
        }
    }
}
