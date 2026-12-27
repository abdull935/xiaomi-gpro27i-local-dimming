using System;
using System.Diagnostics;
using System.Text;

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

    public sealed class DimmingSnapshot
    {
        public readonly DimmingState State;
        public readonly string GpuVendor;
        public readonly string Connector;
        public readonly byte R4A;
        public readonly byte R8C;
        public readonly byte R78;
        public readonly byte R79;
        public readonly byte R3E;
        public readonly byte R87;
        public readonly byte R49;
        public readonly bool HasBacklightInfo;
        public readonly byte BlModeGpio;     // RIU 0x0000042C (bit 2: 0=Global PWM / OSD LD Off, 1=LD SPI)
        public readonly byte GlobalStrength; // SC2E_4B (0x2E80004B, LD backlight brightness 0x10..0xFF)

        public DimmingSnapshot(
            DimmingState state, string gpuVendor, string connector,
            byte r4a, byte r8c, byte r78, byte r79, byte r3e, byte r87, byte r49)
            : this(state, gpuVendor, connector, r4a, r8c, r78, r79, r3e, r87, r49, false, 0, 0)
        {
        }

        public DimmingSnapshot(
            DimmingState state, string gpuVendor, string connector,
            byte r4a, byte r8c, byte r78, byte r79, byte r3e, byte r87, byte r49,
            bool hasBacklightInfo, byte blModeGpio, byte globalStrength)
        {
            State = state;
            GpuVendor = gpuVendor ?? "";
            Connector = connector ?? "";
            R4A = r4a;
            R8C = r8c;
            R78 = r78;
            R79 = r79;
            R3E = r3e;
            R87 = r87;
            R49 = r49;
            HasBacklightInfo = hasBacklightInfo;
            BlModeGpio = blModeGpio;
            GlobalStrength = globalStrength;
        }

        public DimmingSnapshot WithBacklightInfo(byte blModeGpio, byte globalStrength)
        {
            return new DimmingSnapshot(
                State, GpuVendor, Connector,
                R4A, R8C, R78, R79, R3E, R87, R49,
                true, blModeGpio, globalStrength);
        }

        public string FormatRegisters()
        {
            return string.Format("4A={0:X2} 8C={1:X2} 78={2:X2} 79={3:X2} 3E={4:X2} 87={5:X2} 49={6:X2}",
                R4A, R8C, R78, R79, R3E, R87, R49);
        }
    }

    // =========================================================================
    // Typed Exceptions
    // =========================================================================
    public class MonitorNotFoundException : Exception
    {
        public MonitorNotFoundException(string message) : base(message) { }
    }

    public class FirmwareNotVerifiedException : Exception
    {
        public readonly FirmwareGateResult GateResult;

        public FirmwareNotVerifiedException(string message, FirmwareGateResult gateResult)
            : base(message)
        {
            GateResult = gateResult;
        }
    }

    public class PolicyViolationException : Exception
    {
        public PolicyViolationException(string message) : base(message) { }
    }

    public class DdcTimeoutException : Exception
    {
        public DdcTimeoutException(string message) : base(message) { }
    }

    public class DdcProtocolException : Exception
    {
        public readonly string ShortReasonOverride;

        public DdcProtocolException(string message) : base(message) { }

        public DdcProtocolException(string message, string shortReasonOverride) : base(message)
        {
            ShortReasonOverride = shortReasonOverride;
        }
    }

    public class PartialStateException : Exception
    {
        public readonly DimmingSnapshot MeasuredSnapshot;

        public PartialStateException(string message, DimmingSnapshot measuredSnapshot)
            : base(message)
        {
            MeasuredSnapshot = measuredSnapshot;
        }
    }

    // =========================================================================
    // Shared Deadline & Telemetry
    // =========================================================================
    public sealed class Deadline
    {
        private readonly Stopwatch sw;
        private readonly long limitMs;

        public Deadline(int milliseconds)
        {
            if (milliseconds < 0) milliseconds = 0;
            limitMs = milliseconds;
            sw = Stopwatch.StartNew();
        }

        public bool Expired { get { return sw.ElapsedMilliseconds >= limitMs; } }
        public long ElapsedMs { get { return sw.ElapsedMilliseconds; } }
        public int RemainingMs
        {
            get
            {
                long rem = limitMs - sw.ElapsedMilliseconds;
                return rem > 0 ? (int)rem : 0;
            }
        }
    }

    public sealed class OpStats
    {
        public int PrimeCalls;
        public int PrimeRetries;
        public int FastProbes;
        public int ReadRetries;
        public int WriteRetries;
        public long ElapsedMs;
    }

    // =========================================================================
    // Pure DDC/CI Frame Builder & Validator (No I/O)
    // =========================================================================
    public static class DdcFrames
    {
        public const byte DDC_WRITE_ADDR = 0x6E;
        public const byte DDC_READ_ADDR  = 0x6F;
        public const byte DDC_HOST_SRC   = 0x51;
        public const byte DDC_MON_VSRC   = 0x50;

        /// <summary>
        /// Builds a complete DDC/CI write frame:
        /// [0x6E, 0x51, 0x80|len, payload..., xor_chk]
        /// </summary>
        public static byte[] BuildWriteFrame(byte[] payload)
        {
            if (payload == null || payload.Length == 0 || payload.Length > 127)
                throw new ArgumentException("Invalid DDC/CI payload length.");

            byte[] pkt = new byte[payload.Length + 4];
            pkt[0] = DDC_WRITE_ADDR;
            pkt[1] = DDC_HOST_SRC;
            pkt[2] = (byte)(0x80 | payload.Length);
            Array.Copy(payload, 0, pkt, 3, payload.Length);
            byte chk = 0;
            for (int i = 0; i < pkt.Length - 1; i++) chk ^= pkt[i];
            pkt[pkt.Length - 1] = chk;
            return pkt;
        }

        public static byte[] BuildRegReadPayload(uint addr)
        {
            return new byte[]
            {
                0xCC, 0xA8,
                (byte)((addr >> 24) & 0xFF),
                (byte)((addr >> 16) & 0xFF),
                (byte)((addr >> 8) & 0xFF),
                (byte)(addr & 0xFF)
            };
        }

        public static byte[] BuildRegWritePayload(uint addr, byte val)
        {
            return new byte[]
            {
                0xCC, 0xA7,
                (byte)((addr >> 24) & 0xFF),
                (byte)((addr >> 16) & 0xFF),
                (byte)((addr >> 8) & 0xFF),
                (byte)(addr & 0xFF),
                val
            };
        }

        public static byte[] BuildVcpGetPayload(byte vcpCode)
        {
            return new byte[] { 0x01, vcpCode };
        }

        public static byte[] BuildPanelIdPayload()
        {
            return new byte[] { 0xCC, 0x36 };
        }

        /// <summary>
        /// Computes DDC/CI reply XOR checksum with implicit VESA virtual host address 0x50:
        /// chk = 0x50 ^ frame[0] ^ frame[1] ^ ... ^ frame[dataLen + 1].
        /// </summary>
        public static byte ComputeReplyChecksum(byte[] frame, int dataLen)
        {
            byte chk = DDC_MON_VSRC;
            int count = dataLen + 2;
            for (int i = 0; i < count; i++) chk ^= frame[i];
            return chk;
        }

        public static bool IsValidRegReply(byte[] frame)
        {
            if (frame == null || frame.Length < 4) return false;
            if (frame[0] != DDC_WRITE_ADDR || frame[1] != 0x81) return false;
            return frame[3] == ComputeReplyChecksum(frame, 1);
        }

        public static bool IsValidVcpReply(byte[] frame, byte expectedVcpCode, out ushort maxVal, out ushort curVal)
        {
            maxVal = 0;
            curVal = 0;
            if (frame == null || frame.Length < 11) return false;
            if (frame[0] != DDC_WRITE_ADDR || frame[1] != 0x88) return false;
            if (frame[2] != 0x02 || frame[3] != 0x00 || frame[4] != expectedVcpCode) return false;
            if (frame[10] != ComputeReplyChecksum(frame, 8)) return false;

            maxVal = (ushort)((frame[6] << 8) | frame[7]);
            curVal = (ushort)((frame[8] << 8) | frame[9]);
            return true;
        }

        public static bool IsValidVcpReply(byte[] frame, byte expectedVcpCode)
        {
            ushort maxVal, curVal;
            return IsValidVcpReply(frame, expectedVcpCode, out maxVal, out curVal);
        }

        /// <summary>
        /// Checks whether a received buffer starts with a complete, checksum-valid DDC/CI reply frame.
        /// Used by NVAPI read-address probing so garbage bytes starting with 0x6E can never latch a wrong address.
        /// </summary>
        public static bool IsChecksumValidDdcReply(byte[] frame)
        {
            if (frame == null || frame.Length < 4) return false;
            if (frame[0] != DDC_WRITE_ADDR || (frame[1] & 0x80) == 0) return false;
            int dlen = frame[1] & 0x7F;
            if (dlen <= 0 || dlen + 3 > frame.Length) return false;
            return frame[dlen + 2] == ComputeReplyChecksum(frame, dlen);
        }

        public static string FormatHex(byte[] buf, int count)
        {
            if (buf == null || count <= 0) return "";
            int n = count < buf.Length ? count : buf.Length;
            var sb = new StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.AppendFormat("{0:X2}", buf[i]);
            }
            return sb.ToString();
        }

        public static bool TryParsePanelIdReply(byte[] frame, out string panelId)
        {
            panelId = null;
            if (frame == null || frame.Length < 4) return false;
            if (frame[0] != DDC_WRITE_ADDR) return false;
            if ((frame[1] & 0x80) == 0) return false;
            int dlen = frame[1] & 0x7F;
            if (dlen <= 0 || dlen + 3 > frame.Length) return false;
            if (frame[dlen + 2] != ComputeReplyChecksum(frame, dlen)) return false;

            // Trim trailing NUL bytes and non-printable tail
            int strLen = dlen;
            while (strLen > 0 && frame[2 + strLen - 1] == 0x00) strLen--;
            if (strLen <= 0) return false;

            for (int i = 0; i < strLen; i++)
            {
                byte b = frame[2 + i];
                if (b < 0x20 || b > 0x7E) return false;
            }

            panelId = Encoding.ASCII.GetString(frame, 2, strLen);
            return true;
        }
    }

    // =========================================================================
    // Non-Bypassable Command & Write Allowlist Policy
    // =========================================================================
    public static class DdcCommandPolicy
    {
        // Window-relative SC2E scaler register addresses (firmware adds sc_base 0x00102F00)
        public const uint REG_STRENGTH        = 0x2E80004A; // 0x00 = Off, 0xFF = Low/Med/High
        public const uint REG_GLOBAL_STRENGTH = 0x2E80004B; // LD backlight brightness (0x10..0xFF, 0x00 forbidden)
        public const uint REG_ENABLE          = 0x2E80008C; // bit 6 (0x40): 0 = Off, 1 = On
        public const uint REG_GAIN_LO         = 0x2E800078; // bits 7:4: 0=Off, 8=Low, 11=Med, 15=High
        public const uint REG_GAIN_HI         = 0x2E800079; // bit 0: 0
        public const uint REG_PARAM2          = 0x2E80003E; // bits 3:0: 0=Off, 1=Low, 6=Med, 8=High
        public const uint REG_FLOOR1          = 0x2E800087; // 0xF5 = Off/Low, 0x00 = Med/High
        public const uint REG_FLOOR2          = 0x2E800049; // 0xF5 = Off/Low, 0x00 = Med/High

        // Direct volatile RIU backlight-mode GPIO output (bit 23 = 0 bypasses sc_base addition)
        // bit 2 (0x04): 0 = Global PWM (OSD Local Dimming Off), 1 = Local Dimming SPI zone mode
        public const uint REG_BL_MODE_GPIO    = 0x0000042C;

        // Read-only signature registers
        public const uint REG_SIG_48          = 0x2E800048;
        public const uint REG_SIG_B0          = 0x2E8000B0;

        // Exact 11-entry firmware Global Strength LUT (0%..100% in 10% steps) from firmware 1.0.0.7
        private static readonly byte[] LdGlobalStrengthLut = new byte[]
        {
            0x10, 0x1F, 0x2E, 0x48, 0x60, 0x7A, 0x94, 0xAE, 0xC8, 0xE2, 0xFF
        };

        /// <summary>
        /// Maps VCP 0x10 brightness (0..100) to SC2E_4B [Global Strength] (0x10..0xFF)
        /// using the monitor firmware's exact 11-point lookup table with linear interpolation.
        /// </summary>
        public static byte ComputeLdGlobalStrength(int brightness0To100)
        {
            if (brightness0To100 <= 0) return LdGlobalStrengthLut[0];
            if (brightness0To100 >= 100) return LdGlobalStrengthLut[10];

            int idx = brightness0To100 / 10;
            int rem = brightness0To100 % 10;
            int lo = LdGlobalStrengthLut[idx];
            int hi = LdGlobalStrengthLut[idx + 1];
            int val = lo + ((hi - lo) * rem + 5) / 10;
            if (val < 0x10) val = 0x10;
            if (val > 0xFF) val = 0xFF;
            return (byte)val;
        }

        public static void CheckI2cAddress(byte addr8Bit)
        {
            if (addr8Bit != DdcFrames.DDC_WRITE_ADDR && addr8Bit != DdcFrames.DDC_READ_ADDR)
            {
                throw new PolicyViolationException(string.Format(
                    "Forbidden I2C address 0x{0:X2}. Only DDC/CI 0x6E/0x6F is permitted.", addr8Bit));
            }
        }

        public static bool IsAllowedReadAddress(uint addr)
        {
            return addr == REG_STRENGTH ||
                   addr == REG_GLOBAL_STRENGTH ||
                   addr == REG_ENABLE ||
                   addr == REG_GAIN_LO ||
                   addr == REG_GAIN_HI ||
                   addr == REG_PARAM2 ||
                   addr == REG_FLOOR1 ||
                   addr == REG_FLOOR2 ||
                   addr == REG_BL_MODE_GPIO ||
                   addr == REG_SIG_48 ||
                   addr == REG_SIG_B0;
        }

        public static bool IsAllowedWriteAddress(uint addr)
        {
            return addr == REG_STRENGTH ||
                   addr == REG_GLOBAL_STRENGTH ||
                   addr == REG_ENABLE ||
                   addr == REG_GAIN_LO ||
                   addr == REG_GAIN_HI ||
                   addr == REG_PARAM2 ||
                   addr == REG_FLOOR1 ||
                   addr == REG_FLOOR2 ||
                   addr == REG_BL_MODE_GPIO;
        }

        /// <summary>
        /// Central gate for EVERY outgoing DDC/CI payload.
        /// Explicitly rejects VCP Set (0x03), CMD 0xCC 0x30/0x54, 0xFB, pre-shifted 0x2E902Fxx,
        /// and any register/opcode outside the verified allowlist.
        /// </summary>
        public static void CheckPayload(byte[] payload)
        {
            if (payload == null || payload.Length < 2)
                throw new PolicyViolationException("Empty or truncated DDC/CI payload rejected.");

            byte op = payload[0];

            // 1. Read-only VCP Get Feature (0x01) — strictly allowlisted VCP codes only
            if (op == 0x01)
            {
                if (payload.Length != 2)
                    throw new PolicyViolationException("Invalid VCP Get payload length.");

                byte vcp = payload[1];
                if (vcp == 0x10 || vcp == 0xC6 || vcp == 0xC8 || vcp == 0xC9 || vcp == 0xDF || vcp == 0xFD)
                    return;

                throw new PolicyViolationException(string.Format(
                    "VCP Get code 0x{0:X2} is not on the read-only allowlist.", vcp));
            }

            // 2. AlignControl Table #1 (0xCC) — strictly 0x36 (panel ID), 0xA8 (read), 0xA7 (write)
            if (op == 0xCC)
            {
                byte sub = payload[1];
                if (sub == 0x36)
                {
                    if (payload.Length != 2)
                        throw new PolicyViolationException("Invalid CC 36 payload length.");
                    return;
                }

                if (sub == 0xA8)
                {
                    if (payload.Length != 6)
                        throw new PolicyViolationException("Invalid CC A8 read payload length.");
                    uint addr = ReadU32BE(payload, 2);
                    if (!IsAllowedReadAddress(addr))
                    {
                        throw new PolicyViolationException(string.Format(
                            "Forbidden CC A8 read address 0x{0:X8}.", addr));
                    }
                    return;
                }

                if (sub == 0xA7)
                {
                    if (payload.Length != 7)
                        throw new PolicyViolationException("Invalid CC A7 write payload length.");
                    uint addr = ReadU32BE(payload, 2);
                    byte val = payload[6];
                    CheckWriteAddressAndStandaloneValue(addr, val);
                    return;
                }

                throw new PolicyViolationException(string.Format(
                    "Forbidden vendor subcommand CC 0x{0:X2}.", sub));
            }

            throw new PolicyViolationException(string.Format(
                "Forbidden DDC/CI opcode 0x{0:X2}.", op));
        }

        /// <summary>
        /// Validates address and value constraints that can be checked without a pre-read value.
        /// </summary>
        private static void CheckWriteAddressAndStandaloneValue(uint addr, byte val)
        {
            if (!IsAllowedWriteAddress(addr))
            {
                throw new PolicyViolationException(string.Format(
                    "Forbidden CC A7 write address 0x{0:X8}.", addr));
            }

            if (addr == REG_STRENGTH)
            {
                if (val != 0x00 && val != 0xFF)
                    throw new PolicyViolationException(string.Format("Forbidden value 0x{0:X2} for SC2E_4A.", val));
                return;
            }

            if (addr == REG_GLOBAL_STRENGTH)
            {
                if (val < 0x10)
                    throw new PolicyViolationException(string.Format("Forbidden value 0x{0:X2} for SC2E_4B (minimum safe brightness is 0x10).", val));
                return;
            }

            if (addr == REG_FLOOR1 || addr == REG_FLOOR2)
            {
                if (val != 0x00 && val != 0xF5)
                    throw new PolicyViolationException(string.Format("Forbidden floor value 0x{0:X2} for 0x{1:X8}.", val, addr));
                return;
            }

            if (addr == REG_GAIN_LO)
            {
                byte hi = (byte)(val & 0xF0);
                if (hi != 0x00 && hi != 0x80 && hi != 0xB0 && hi != 0xF0)
                    throw new PolicyViolationException(string.Format("Forbidden gain nibble 0x{0:X2} for SC2E_78.", hi));
                return;
            }

            if (addr == REG_GAIN_HI)
            {
                if ((val & 0x01) != 0)
                    throw new PolicyViolationException(string.Format("Forbidden bit 0 = 1 (0x{0:X2}) for SC2E_79.", val));
                return;
            }

            if (addr == REG_PARAM2)
            {
                byte lo = (byte)(val & 0x0F);
                if (lo != 0x00 && lo != 0x01 && lo != 0x06 && lo != 0x08)
                    throw new PolicyViolationException(string.Format("Forbidden param2 nibble 0x{0:X2} for SC2E_3E.", lo));
                return;
            }
        }

        /// <summary>
        /// Full pre-write validation including masked read-modify-write preservation checks.
        /// </summary>
        public static void CheckWrite(uint addr, byte newVal, byte preReadVal)
        {
            CheckWriteAddressAndStandaloneValue(addr, newVal);

            if (addr == REG_ENABLE)
            {
                if ((newVal & 0xBF) != (preReadVal & 0xBF))
                {
                    throw new PolicyViolationException(string.Format(
                        "SC2E_8C write 0x{0:X2} modifies masked bits outside bit 6 (pre=0x{1:X2}).", newVal, preReadVal));
                }
            }
            else if (addr == REG_GAIN_LO)
            {
                if ((newVal & 0x0F) != (preReadVal & 0x0F))
                {
                    throw new PolicyViolationException(string.Format(
                        "SC2E_78 write 0x{0:X2} modifies preserved low nibble (pre=0x{1:X2}).", newVal, preReadVal));
                }
            }
            else if (addr == REG_GAIN_HI)
            {
                if ((newVal & 0xFE) != (preReadVal & 0xFE))
                {
                    throw new PolicyViolationException(string.Format(
                        "SC2E_79 write 0x{0:X2} modifies preserved upper bits (pre=0x{1:X2}).", newVal, preReadVal));
                }
            }
            else if (addr == REG_PARAM2)
            {
                if ((newVal & 0xF0) != (preReadVal & 0xF0))
                {
                    throw new PolicyViolationException(string.Format(
                        "SC2E_3E write 0x{0:X2} modifies preserved high nibble (pre=0x{1:X2}).", newVal, preReadVal));
                }
            }
            else if (addr == REG_BL_MODE_GPIO)
            {
                if ((newVal & 0xFB) != (preReadVal & 0xFB))
                {
                    throw new PolicyViolationException(string.Format(
                        "RIU 0x042C write 0x{0:X2} modifies masked GPIO bits outside bit 2 (pre=0x{1:X2}).", newVal, preReadVal));
                }
            }
        }

        /// <summary>
        /// Returns the controlled bit mask for an allowed register write (1-bits are controlled by this app;
        /// 0-bits are preserved read-modify-write bits owned by monitor firmware).
        /// </summary>
        public static byte GetControlledBitMask(uint addr)
        {
            if (addr == REG_ENABLE) return 0x40;
            if (addr == REG_GAIN_LO) return 0xF0;
            if (addr == REG_GAIN_HI) return 0x01;
            if (addr == REG_PARAM2) return 0x0F;
            if (addr == REG_BL_MODE_GPIO) return 0x04;
            return 0xFF;
        }

        private static uint ReadU32BE(byte[] b, int offset)
        {
            return ((uint)b[offset] << 24) |
                   ((uint)b[offset + 1] << 16) |
                   ((uint)b[offset + 2] << 8) |
                   (uint)b[offset + 3];
        }
    }

    // =========================================================================
    // Pluggable Buffer Priming (Fixes H1: Request-Bound Register Reads)
    // =========================================================================
    internal interface IBufferPrimer
    {
        string Name { get; }
        void ResetSessionState();
        void NotifyTransportFault();
        void NotifyVcpPrimed();
        bool EnsureReadyForRegRead(IDdcSession session, Deadline deadline, OpStats stats, Action<int> sleep);
    }

    /// <summary>
    /// Strict VCP 0x10 primer: overwrites the monitor TX buffer with a VCP 0x10 reply
    /// (length byte 0x88, echoing 0x10) before EVERY single register read.
    /// Guarantees a dropped CC A8 write can never replay an older 6E 81 register reply.
    /// </summary>
    internal sealed class VcpBufferPrimer : IBufferPrimer
    {
        public const int VcpReplyDelayMs = 25;
        public const int PostReplyGapMs = 5;
        public const int RetryBackoffMs = 10;

        public string Name { get { return "AlwaysVcp0x10"; } }

        public void ResetSessionState() { }
        public void NotifyTransportFault() { }
        public void NotifyVcpPrimed() { }

        public bool EnsureReadyForRegRead(IDdcSession session, Deadline deadline, OpStats stats, Action<int> sleep)
        {
            return PrimeWithVcp10(session, deadline, stats, sleep);
        }

        internal static bool PrimeWithVcp10(IDdcSession session, Deadline deadline, OpStats stats, Action<int> sleep)
        {
            byte[] req = DdcFrames.BuildVcpGetPayload(0x10);
            byte[] reply = new byte[11];

            while (!deadline.Expired)
            {
                DdcCommandPolicy.CheckPayload(req);
                if (session.WriteDdcPayload(req))
                {
                    sleep(VcpReplyDelayMs);
                    Array.Clear(reply, 0, reply.Length);
                    if (session.ReadDdcRaw(reply) && DdcFrames.IsValidVcpReply(reply, 0x10))
                    {
                        stats.PrimeCalls++;
                        sleep(PostReplyGapMs);
                        return true;
                    }
                }
                stats.PrimeRetries++;
                sleep(RetryBackoffMs);
            }
            return false;
        }
    }

    /// <summary>
    /// Adaptive Probe-or-Prime strategy:
    /// 1. Hard-primes with VCP 0x10 at session start, after any transport fault, or periodically.
    /// 2. Before each subsequent register read, performs a fast 8-byte probe read (~2ms on DP AUX):
    ///    - If the probe succeeds AND does NOT look like a 6E 81 register reply, the TX read head
    ///      is empirically proven NOT to hold a stale 6E 81 frame (fast path on real Xiaomi hardware).
    ///    - If the probe fails OR returns a 6E 81 frame (e.g., ReplayLastReply hardware/driver or
    ///      an unconsumed reply), immediately falls back to VCP 0x10 hard priming and latches
    ///      alwaysHardPrime for replay-style transports.
    /// Mathematically eliminates stale 6E 81 acceptance in both PointerNotReset and ReplayLastReply
    /// while running ~2.5x faster on DisplayPort 180Hz.
    /// </summary>
    internal sealed class AdaptiveProbeOrPrimeBufferPrimer : IBufferPrimer
    {
        private const int MaxFastReadsBetweenHardPrimes = 64;

        private bool needHardPrime = true;
        private bool replayModeDetected = false;
        private int readsSinceHardPrime = 0;

        public string Name { get { return replayModeDetected ? "Adaptive(LatchedVcp0x10)" : "AdaptiveProbeOrPrime"; } }

        public void ResetSessionState()
        {
            needHardPrime = true;
            replayModeDetected = false;
            readsSinceHardPrime = 0;
        }

        public void NotifyTransportFault()
        {
            needHardPrime = true;
        }

        public void NotifyVcpPrimed()
        {
            // A valid VCP Get reply (6E 88 ...) just overwrote offset 0 of the monitor TX buffer,
            // so the next register read cannot possibly alias a stale 6E 81 reply.
            needHardPrime = false;
            readsSinceHardPrime = 0;
        }

        public bool EnsureReadyForRegRead(IDdcSession session, Deadline deadline, OpStats stats, Action<int> sleep)
        {
            if (needHardPrime || replayModeDetected || readsSinceHardPrime >= MaxFastReadsBetweenHardPrimes)
            {
                if (!VcpBufferPrimer.PrimeWithVcp10(session, deadline, stats, sleep))
                    return false;
                needHardPrime = false;
                readsSinceHardPrime = 0;
                return true;
            }

            byte[] probe = new byte[8];
            stats.FastProbes++;
            if (!session.ReadDdcRaw(probe))
            {
                needHardPrime = true;
                if (!VcpBufferPrimer.PrimeWithVcp10(session, deadline, stats, sleep))
                    return false;
                needHardPrime = false;
                readsSinceHardPrime = 0;
                return true;
            }

            if (DdcFrames.IsValidRegReply(probe))
            {
                // Monitor either replayed offset 0 (ReplayLastReply) or had an unconsumed 6E 81.
                // Latch hard-prime mode and overwrite offset 0 with VCP 0x10 right now.
                replayModeDetected = true;
                needHardPrime = true;
                if (!VcpBufferPrimer.PrimeWithVcp10(session, deadline, stats, sleep))
                    return false;
                needHardPrime = false;
                readsSinceHardPrime = 0;
                return true;
            }

            readsSinceHardPrime++;
            return true;
        }
    }

    // =========================================================================
    // Multi-Factor Firmware Gate (Fixes H2 with Live-Verified Hardware Signals)
    // =========================================================================
    public sealed class FirmwareFingerprint
    {
        public readonly string Name;
        public readonly string EdidModel;
        public readonly string PanelIdSubstring;
        public readonly ushort ExpectedVcpC9;
        public readonly ushort ExpectedVcpC8;
        public readonly ushort ExpectedVcpC6;
        public readonly ushort ExpectedVcpFD;

        public FirmwareFingerprint(
            string name, string edidModel, string panelIdSubstring,
            ushort expectedVcpC9, ushort expectedVcpC8, ushort expectedVcpC6, ushort expectedVcpFD)
        {
            Name = name;
            EdidModel = edidModel ?? "";
            PanelIdSubstring = panelIdSubstring;
            ExpectedVcpC9 = expectedVcpC9;
            ExpectedVcpC8 = expectedVcpC8;
            ExpectedVcpC6 = expectedVcpC6;
            ExpectedVcpFD = expectedVcpFD;
        }
    }

    public static class KnownFirmware
    {
        public const string ExpectedPanelSubstring = "MST9U5_PanelCMIM236HGJ_L21";

        // Captured LIVE via read-only probe on Xiaomi G Pro 27i (XMI27B2, 1.0.0.7) over DisplayPort 180Hz:
        //   VCP 0xC9 (Firmware Level):  6E 88 02 00 C9 01 FF FF 00 00 7C -> 0x0000 (Xiaomi left C9 unpopulated)
        //   VCP 0xC8 (Controller Type): 6E 88 02 00 C8 01 00 00 56 05 2E -> 0x5605 (MediaTek/MStar)
        //   VCP 0xC6 (App Enable Key):  6E 88 02 00 C6 01 FF FF 45 CC FA -> 0x45CC
        //   VCP 0xFD (Vendor VCP):      6E 88 02 00 FD 01 FF FF 00 74 3C -> 0x0074
        //   CMD CC 36 (16+16 chunked):  6E 9B "MST9U5_PanelCMIM236HGJ_L21\0" D7
        public static readonly FirmwareFingerprint[] VerifiedProfiles = new FirmwareFingerprint[]
        {
            new FirmwareFingerprint(
                "Xiaomi G Pro 27i 1.0.0.7",
                "XMI27B2",
                ExpectedPanelSubstring,
                0x0000, // VCP 0xC9 (unpopulated 0x0000 on 1.0.0.7; verified alongside C8/C6/FD + CC 36)
                0x5605, // VCP 0xC8 (MediaTek/MStar controller)
                0x45CC, // VCP 0xC6 (Application Enable Key)
                0x0074  // VCP 0xFD (Vendor-specific code)
            ),
            // Captured LIVE via read-only probe on Redmi G Pro 27 CN (XMIB015):
            //   - Firmware 1.0.19 (RTX 3070 DP) and Firmware 1.0.12 (RX 6600 DP, Issue #8)
            //   - Across all 4 OSD modes (Off/Low/Medium/High); VCP C9=0x0000, C8=0x5605, C6=0x45CC, FD=0x0074,
            //     panel string, RIU 0x042C, SC2E_4B, and all 7 SC2E registers match 1.0.0.7 byte-for-byte.
            new FirmwareFingerprint(
                "Redmi G Pro 27 1.0.12 / 1.0.19",
                "XMIB015",
                ExpectedPanelSubstring,
                0x0000,
                0x5605,
                0x45CC,
                0x0074
            )
        };
    }

    public sealed class FirmwareGateResult
    {
        public readonly bool Passed;
        public readonly bool TimedOut;
        public readonly bool UsedUnverifiedOverride;
        public readonly string EdidModel;
        public readonly string MatchedProfileName;
        public readonly string Reason;
        public readonly string PanelId;
        public readonly string RawPanelHex;
        public readonly bool HasC9;
        public readonly ushort VcpC9;
        public readonly string RawC9Hex;
        public readonly bool HasC8;
        public readonly ushort VcpC8;
        public readonly bool HasC6;
        public readonly ushort VcpC6;
        public readonly bool HasFD;
        public readonly ushort VcpFD;
        public readonly bool HasRegs;
        public readonly byte Sig48;
        public readonly byte SigB0;
        public readonly byte Reg79;

        public FirmwareGateResult(
            bool passed, bool timedOut, bool usedUnverifiedOverride, string edidModel, string matchedProfileName, string reason,
            string panelId, string rawPanelHex,
            bool hasC9, ushort vcpC9, string rawC9Hex,
            bool hasC8, ushort vcpC8,
            bool hasC6, ushort vcpC6,
            bool hasFD, ushort vcpFD,
            bool hasRegs, byte sig48, byte sigB0, byte reg79)
        {
            Passed = passed;
            TimedOut = timedOut;
            UsedUnverifiedOverride = usedUnverifiedOverride;
            EdidModel = edidModel ?? "";
            MatchedProfileName = matchedProfileName ?? "";
            Reason = reason ?? "";
            PanelId = panelId ?? "";
            RawPanelHex = rawPanelHex ?? "";
            HasC9 = hasC9; VcpC9 = vcpC9; RawC9Hex = rawC9Hex ?? "";
            HasC8 = hasC8; VcpC8 = vcpC8;
            HasC6 = hasC6; VcpC6 = vcpC6;
            HasFD = hasFD; VcpFD = vcpFD;
            HasRegs = hasRegs; Sig48 = sig48; SigB0 = sigB0; Reg79 = reg79;
        }
    }

    // =========================================================================
    // Typed Operation Result (Fixes H3: Explicit Error Kinds & Diagnostics)
    // =========================================================================
    public enum OperationErrorKind
    {
        None,
        MonitorNotFound,
        FirmwareNotVerified,
        PolicyViolation,
        Timeout,
        ProtocolError,
        PartialState,
        UnknownError
    }

    public sealed class OperationResult
    {
        public readonly bool Success;
        public readonly DimmingState State;
        public readonly DimmingSnapshot Snapshot;
        public readonly FirmwareGateResult GateResult;
        public readonly OperationErrorKind ErrorKind;
        public readonly string ShortReason;
        public readonly string Message;
        public readonly string GpuVendor;
        public readonly string Connector;
        public readonly OpStats Stats;

        public OperationResult(
            bool success, DimmingState state, DimmingSnapshot snapshot, FirmwareGateResult gateResult,
            OperationErrorKind errorKind, string shortReason, string message,
            string gpuVendor, string connector, OpStats stats)
        {
            Success = success;
            State = state;
            Snapshot = snapshot;
            GateResult = gateResult;
            ErrorKind = errorKind;
            ShortReason = shortReason ?? "";
            Message = message ?? "";
            GpuVendor = gpuVendor ?? "";
            Connector = connector ?? "";
            Stats = stats ?? new OpStats();
        }

        public bool IsSafetyAbort
        {
            get
            {
                return ErrorKind == OperationErrorKind.FirmwareNotVerified ||
                       ErrorKind == OperationErrorKind.PolicyViolation ||
                       ErrorKind == OperationErrorKind.PartialState;
            }
        }

        public static OperationResult Ok(DimmingSnapshot snap, FirmwareGateResult gate, OpStats stats)
        {
            return new OperationResult(
                true,
                snap != null ? snap.State : DimmingState.Unknown,
                snap,
                gate,
                OperationErrorKind.None,
                "",
                "",
                snap != null ? snap.GpuVendor : "",
                snap != null ? snap.Connector : "",
                stats);
        }

        public static OperationResult FromException(Exception ex, string gpuVendor, string connector, FirmwareGateResult gate, OpStats stats)
        {
            var notFound = ex as MonitorNotFoundException;
            if (notFound != null)
                return new OperationResult(false, DimmingState.Unknown, null, gate,
                    OperationErrorKind.MonitorNotFound, "Monitor not found", notFound.Message, gpuVendor, connector, stats);

            var fwEx = ex as FirmwareNotVerifiedException;
            if (fwEx != null)
                return new OperationResult(false, DimmingState.Unknown, null, fwEx.GateResult ?? gate,
                    OperationErrorKind.FirmwareNotVerified, "Firmware not verified (read-only)", fwEx.Message, gpuVendor, connector, stats);

            var polEx = ex as PolicyViolationException;
            if (polEx != null)
                return new OperationResult(false, DimmingState.Unknown, null, gate,
                    OperationErrorKind.PolicyViolation, "Blocked by safety policy", polEx.Message, gpuVendor, connector, stats);

            var partEx = ex as PartialStateException;
            if (partEx != null)
                return new OperationResult(false, partEx.MeasuredSnapshot != null ? partEx.MeasuredSnapshot.State : DimmingState.Unknown,
                    partEx.MeasuredSnapshot, gate,
                    OperationErrorKind.PartialState, "Partial state (rollback incomplete)", partEx.Message, gpuVendor, connector, stats);

            var toEx = ex as DdcTimeoutException;
            if (toEx != null)
                return new OperationResult(false, DimmingState.Unknown, null, gate,
                    OperationErrorKind.Timeout, "Monitor DDC timeout", toEx.Message, gpuVendor, connector, stats);

            var protoEx = ex as DdcProtocolException;
            if (protoEx != null)
                return new OperationResult(false, DimmingState.Unknown, null, gate,
                    OperationErrorKind.ProtocolError,
                    !string.IsNullOrEmpty(protoEx.ShortReasonOverride) ? protoEx.ShortReasonOverride : "Monitor protocol error",
                    protoEx.Message, gpuVendor, connector, stats);

            return new OperationResult(false, DimmingState.Unknown, null, gate,
                OperationErrorKind.UnknownError, "Unexpected error", ex != null ? ex.Message : "Unknown error", gpuVendor, connector, stats);
        }
    }
}
