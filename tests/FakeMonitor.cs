using System;
using System.Collections.Generic;
using System.Text;

namespace XiaomiDimming
{
    internal enum FakeStaleMode
    {
        /// <summary>
        /// Real Xiaomi G Pro 27i hardware behavior: reading advances TX pointer into
        /// linear SRAM bytes (e.g. E6 D2 D0 A4...) so a dropped write returns non-6E-81 bytes.
        /// </summary>
        PointerNotReset,

        /// <summary>
        /// H1 worst case: after a dropped write, the monitor replays offset 0 of the
        /// previous valid reply (so a previous 6E 81 val chk passes checksum again!).
        /// </summary>
        ReplayLastReply
    }

    internal sealed class FakeMonitor : IDdcSession
    {
        public readonly Dictionary<uint, byte> Regs = new Dictionary<uint, byte>();
        public readonly byte[] TxBuf = new byte[160];

        public FakeStaleMode StaleMode = FakeStaleMode.PointerNotReset;
        public double WriteDropRate = 0.0;
        public double ReadFailRate = 0.0;
        public int HangAfterNOps = -1;
        public int HangAfterRegWriteCount = -1; // Permanent hang immediately after N-th CC A7 write lands
        public uint ForceWriteFailAddress = 0;  // Fails all writes to one specific register (rollback still succeeds!)
        public bool SimulateDpAux16ByteBug = false;

        // One-shot VSync ISR wrong-bank read glitch injection (models MT9800 0x0542B0 non-atomic bank switch)
        public uint OneShotReadGlitchAddr = 0;
        public byte OneShotReadGlitchVal = 0;
        public Action<uint, byte> OnRegWritten = null;

        // Configurable identity / firmware profile
        public string PanelIdString = KnownFirmware.ExpectedPanelSubstring;
        public ushort VcpBrightness = 100;
        public ushort VcpC9 = 0x0000;
        public ushort VcpC8 = 0x5605;
        public ushort VcpC6 = 0x45CC;
        public ushort VcpFD = 0x0074;
        public ushort VcpDF = 0x0201;

        public int TotalOps { get; private set; }
        public int WriteCommandsDelivered { get; private set; }
        public int RegWriteAttempts { get; private set; }
        public int RegWritesApplied { get; private set; }

        private readonly Random rng;
        private int txPtr = 0;
        private int lastReplyLen = 0;
        private bool lastWriteDropped = false;

        public string GpuVendor { get { return "FakeGPU"; } }
        public string Connector { get { return "FakeDP"; } }
        public string EdidModel { get; set; }

        public FakeMonitor(int seed)
        {
            rng = new Random(seed);
            EdidModel = "XMI27B2";

            // Real Xiaomi G Pro 27i Off snapshot + signature registers
            Regs[DdcCommandPolicy.REG_STRENGTH]        = 0x00;
            Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF;
            Regs[DdcCommandPolicy.REG_ENABLE]          = 0x00;
            Regs[DdcCommandPolicy.REG_GAIN_LO]         = 0x03; // Preserved low nibble 0x03
            Regs[DdcCommandPolicy.REG_GAIN_HI]         = 0x24; // Preserved upper bits 0x24
            Regs[DdcCommandPolicy.REG_PARAM2]          = 0x80; // Preserved high nibble 0x80
            Regs[DdcCommandPolicy.REG_FLOOR1]          = 0xF5;
            Regs[DdcCommandPolicy.REG_FLOOR2]          = 0xF5;
            Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]    = 0xF5; // Default OSD-ON LD-SPI mode (bit 2 = 1)
            Regs[DdcCommandPolicy.REG_SIG_48]          = 0xFF;
            Regs[DdcCommandPolicy.REG_SIG_B0]          = 0xFF;

            // Fill tail of TX buffer with realistic non-6E-81 hardware SRAM bytes observed on XMI27B2
            byte[] tail = new byte[] {
                0xE6, 0xD2, 0xD0, 0xA4, 0x0A, 0xF9, 0xAB, 0x2F,
                0x63, 0x23, 0x6E, 0xA3, 0x4E, 0x58, 0xEF, 0xD2,
                0x78, 0x6D, 0x3B, 0xDE, 0xFD, 0x7E, 0x4D, 0xAA,
                0xB6, 0x0C, 0x59, 0x4F, 0x74, 0x3C, 0xF8, 0xDA
            };
            for (int i = 0; i < TxBuf.Length; i++)
                TxBuf[i] = tail[i % tail.Length];
        }

        public void SetModeRegistersDirectly(DimmingState state)
        {
            switch (state)
            {
                case DimmingState.Off:
                    Regs[DdcCommandPolicy.REG_STRENGTH] = 0x00;
                    Regs[DdcCommandPolicy.REG_ENABLE]   = (byte)(Regs[DdcCommandPolicy.REG_ENABLE] & 0xBF);
                    Regs[DdcCommandPolicy.REG_GAIN_LO]  = (byte)((Regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0x00);
                    Regs[DdcCommandPolicy.REG_GAIN_HI]  = (byte)(Regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE);
                    Regs[DdcCommandPolicy.REG_PARAM2]   = (byte)((Regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x00);
                    Regs[DdcCommandPolicy.REG_FLOOR1]   = 0xF5;
                    Regs[DdcCommandPolicy.REG_FLOOR2]   = 0xF5;
                    break;
                case DimmingState.Low:
                    Regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF;
                    Regs[DdcCommandPolicy.REG_ENABLE]   = (byte)(Regs[DdcCommandPolicy.REG_ENABLE] | 0x40);
                    Regs[DdcCommandPolicy.REG_GAIN_LO]  = (byte)((Regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0x80);
                    Regs[DdcCommandPolicy.REG_GAIN_HI]  = (byte)(Regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE);
                    Regs[DdcCommandPolicy.REG_PARAM2]   = (byte)((Regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x01);
                    Regs[DdcCommandPolicy.REG_FLOOR1]   = 0xF5;
                    Regs[DdcCommandPolicy.REG_FLOOR2]   = 0xF5;
                    break;
                case DimmingState.Medium:
                    Regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF;
                    Regs[DdcCommandPolicy.REG_ENABLE]   = (byte)(Regs[DdcCommandPolicy.REG_ENABLE] | 0x40);
                    Regs[DdcCommandPolicy.REG_GAIN_LO]  = (byte)((Regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0xB0);
                    Regs[DdcCommandPolicy.REG_GAIN_HI]  = (byte)(Regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE);
                    Regs[DdcCommandPolicy.REG_PARAM2]   = (byte)((Regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x06);
                    Regs[DdcCommandPolicy.REG_FLOOR1]   = 0x00;
                    Regs[DdcCommandPolicy.REG_FLOOR2]   = 0x00;
                    break;
                case DimmingState.High:
                    Regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF;
                    Regs[DdcCommandPolicy.REG_ENABLE]   = (byte)(Regs[DdcCommandPolicy.REG_ENABLE] | 0x40);
                    Regs[DdcCommandPolicy.REG_GAIN_LO]  = (byte)((Regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0xF0);
                    Regs[DdcCommandPolicy.REG_GAIN_HI]  = (byte)(Regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE);
                    Regs[DdcCommandPolicy.REG_PARAM2]   = (byte)((Regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x08);
                    Regs[DdcCommandPolicy.REG_FLOOR1]   = 0x00;
                    Regs[DdcCommandPolicy.REG_FLOOR2]   = 0x00;
                    break;
            }
        }

        public DimmingState GetExactHardwareState()
        {
            return DimmingEngine.DecodeState(
                Regs[DdcCommandPolicy.REG_STRENGTH],
                Regs[DdcCommandPolicy.REG_ENABLE],
                Regs[DdcCommandPolicy.REG_GAIN_LO],
                Regs[DdcCommandPolicy.REG_GAIN_HI],
                Regs[DdcCommandPolicy.REG_PARAM2],
                Regs[DdcCommandPolicy.REG_FLOOR1],
                Regs[DdcCommandPolicy.REG_FLOOR2]);
        }

        private void EnforceHardwareAllowlist(byte[] payload)
        {
            // Independent safety check inside FakeMonitor so any policy bypass fails tests immediately.
            if (payload == null || payload.Length < 2)
                throw new InvalidOperationException("FakeMonitor received empty/short payload!");

            byte op = payload[0];
            if (op == 0x01)
            {
                byte v = payload[1];
                if (payload.Length != 2 || (v != 0x10 && v != 0xC6 && v != 0xC8 && v != 0xC9 && v != 0xDF && v != 0xFD))
                    throw new InvalidOperationException("FakeMonitor received forbidden VCP Get: 0x" + v.ToString("X2"));
                return;
            }
            if (op == 0xCC)
            {
                byte sub = payload[1];
                if (sub == 0x36 && payload.Length == 2) return;
                if (sub == 0xA8 && payload.Length == 6)
                {
                    uint addr = ReadU32BE(payload, 2);
                    if ((addr & 0xFFFF0000u) == 0x2E900000u)
                        throw new InvalidOperationException("FATAL: FakeMonitor received pre-shifted 0x2E902Fxx MCU-stall address!");
                    if (!DdcCommandPolicy.IsAllowedReadAddress(addr))
                        throw new InvalidOperationException("FakeMonitor received disallowed read addr: 0x" + addr.ToString("X8"));
                    return;
                }
                if (sub == 0xA7 && payload.Length == 7)
                {
                    uint addr = ReadU32BE(payload, 2);
                    if ((addr & 0xFFFF0000u) == 0x2E900000u)
                        throw new InvalidOperationException("FATAL: FakeMonitor received pre-shifted 0x2E902Fxx write address!");
                    if (!DdcCommandPolicy.IsAllowedWriteAddress(addr))
                        throw new InvalidOperationException("FakeMonitor received disallowed write addr: 0x" + addr.ToString("X8"));
                    byte pre = Regs[addr];
                    DdcCommandPolicy.CheckWrite(addr, payload[6], pre);
                    return;
                }
            }
            throw new InvalidOperationException("FakeMonitor received FORBIDDEN command opcode 0x" + op.ToString("X2"));
        }

        public bool WriteDdcPayload(byte[] payload)
        {
            EnforceHardwareAllowlist(payload);
            TotalOps++;

            if (HangAfterNOps >= 0 && TotalOps > HangAfterNOps)
                return false;
            if (HangAfterRegWriteCount >= 0 && RegWritesApplied >= HangAfterRegWriteCount)
                return false;

            if (payload[0] == 0xCC && payload[1] == 0xA7)
            {
                RegWriteAttempts++;
                uint waddr = ReadU32BE(payload, 2);
                if (ForceWriteFailAddress != 0 && waddr == ForceWriteFailAddress)
                {
                    lastWriteDropped = true;
                    return false;
                }
            }

            // Simulate silent DP AUX write drop (returns true to caller, monitor never received it!)
            if (WriteDropRate > 0.0 && rng.NextDouble() < WriteDropRate)
            {
                lastWriteDropped = true;
                return true;
            }

            lastWriteDropped = false;
            WriteCommandsDelivered++;

            byte op = payload[0];
            if (op == 0x01)
            {
                byte vcp = payload[1];
                ushort maxV = 0xFFFF, curV = 0;
                if (vcp == 0x10) { maxV = 100; curV = VcpBrightness; }
                else if (vcp == 0xC9) { maxV = 0xFFFF; curV = VcpC9; }
                else if (vcp == 0xC8) { maxV = 0x0000; curV = VcpC8; }
                else if (vcp == 0xC6) { maxV = 0xFFFF; curV = VcpC6; }
                else if (vcp == 0xFD) { maxV = 0xFFFF; curV = VcpFD; }
                else if (vcp == 0xDF) { maxV = 0x00FF; curV = VcpDF; }

                byte[] reply = new byte[11];
                reply[0] = 0x6E;
                reply[1] = 0x88;
                reply[2] = 0x02;
                reply[3] = 0x00;
                reply[4] = vcp;
                reply[5] = (vcp == 0x10) ? (byte)0x00 : (byte)0x01;
                reply[6] = (byte)(maxV >> 8);
                reply[7] = (byte)(maxV & 0xFF);
                reply[8] = (byte)(curV >> 8);
                reply[9] = (byte)(curV & 0xFF);
                reply[10] = DdcFrames.ComputeReplyChecksum(reply, 8);
                LoadTxReply(reply);
                return true;
            }

            if (op == 0xCC && payload[1] == 0x36)
            {
                byte[] ascii = Encoding.ASCII.GetBytes(PanelIdString);
                int dlen = ascii.Length + 1; // include NUL terminator as observed on hardware (27 bytes -> 0x9B)
                byte[] reply = new byte[dlen + 3];
                reply[0] = 0x6E;
                reply[1] = (byte)(0x80 | dlen);
                Array.Copy(ascii, 0, reply, 2, ascii.Length);
                reply[2 + ascii.Length] = 0x00;
                reply[dlen + 2] = DdcFrames.ComputeReplyChecksum(reply, dlen);
                LoadTxReply(reply);
                return true;
            }

            if (op == 0xCC && payload[1] == 0xA8)
            {
                uint addr = ReadU32BE(payload, 2);
                byte val = Regs[addr];
                if (OneShotReadGlitchAddr != 0 && addr == OneShotReadGlitchAddr)
                {
                    val = OneShotReadGlitchVal;
                    OneShotReadGlitchAddr = 0; // Fire once, just like a 1-in-1,400 VSync ISR race
                }
                byte[] reply = new byte[4];
                reply[0] = 0x6E;
                reply[1] = 0x81;
                reply[2] = val;
                reply[3] = DdcFrames.ComputeReplyChecksum(reply, 1);
                LoadTxReply(reply);
                return true;
            }

            if (op == 0xCC && payload[1] == 0xA7)
            {
                uint addr = ReadU32BE(payload, 2);
                Regs[addr] = payload[6];
                RegWritesApplied++;
                if (OnRegWritten != null) OnRegWritten(addr, payload[6]);
                // CC A7 produces no meaningful reply (does not touch TX buffer)
                return true;
            }

            return true;
        }

        public bool ReadDdcRaw(byte[] recvBuf)
        {
            TotalOps++;
            if (HangAfterNOps >= 0 && TotalOps > HangAfterNOps)
                return false;
            if (HangAfterRegWriteCount >= 0 && RegWritesApplied >= HangAfterRegWriteCount)
                return false;

            if (ReadFailRate > 0.0 && rng.NextDouble() < ReadFailRate)
                return false;

            if (SimulateDpAux16ByteBug && recvBuf.Length > 16)
            {
                // Reproduce real AMD ADL DP AUX bug where >16-byte single reads lose bytes 0..15
                int start = Math.Min(16, TxBuf.Length - recvBuf.Length);
                Array.Copy(TxBuf, start, recvBuf, 0, recvBuf.Length);
                txPtr = start + recvBuf.Length;
                return true;
            }

            if (StaleMode == FakeStaleMode.ReplayLastReply && lastWriteDropped)
            {
                // Worst-case H1 stale behavior: replays offset 0 of last valid reply!
                int copyLen = Math.Min(recvBuf.Length, TxBuf.Length);
                Array.Copy(TxBuf, 0, recvBuf, 0, copyLen);
                return true;
            }

            if (StaleMode == FakeStaleMode.ReplayLastReply && txPtr >= lastReplyLen)
            {
                // In ReplayLastReply mode, repeated reads after consuming the frame keep replaying offset 0!
                int copyLen = Math.Min(recvBuf.Length, TxBuf.Length);
                Array.Copy(TxBuf, 0, recvBuf, 0, copyLen);
                return true;
            }

            for (int i = 0; i < recvBuf.Length; i++)
            {
                int idx = txPtr + i;
                recvBuf[i] = idx < TxBuf.Length ? TxBuf[idx] : (byte)0xAA;
            }
            txPtr += recvBuf.Length;
            return true;
        }

        private void LoadTxReply(byte[] reply)
        {
            Array.Copy(reply, 0, TxBuf, 0, reply.Length);
            lastReplyLen = reply.Length;
            txPtr = 0;
        }

        private static uint ReadU32BE(byte[] b, int offset)
        {
            return ((uint)b[offset] << 24) |
                   ((uint)b[offset + 1] << 16) |
                   ((uint)b[offset + 2] << 8) |
                   (uint)b[offset + 3];
        }

        public void Dispose() { }
    }
}
