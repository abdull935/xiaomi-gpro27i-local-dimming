using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace XiaomiDimming
{
    internal static class SelfTests
    {
        private static int passed = 0;
        private static int failed = 0;
        private static readonly Action<int> NoSleep = delegate(int ms) { };

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("ASSERT FAILED: " + msg);
        }

        private static void AssertBytesEqual(byte[] expected, byte[] actual, string label)
        {
            Assert(actual != null && actual.Length == expected.Length,
                string.Format("{0}: length mismatch (expected {1}, actual {2})",
                    label, expected.Length, actual == null ? -1 : actual.Length));
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                {
                    throw new Exception(string.Format(
                        "{0}: byte[{1}] mismatch (expected 0x{2:X2}, actual 0x{3:X2})",
                        label, i, expected[i], actual[i]));
                }
            }
        }

        private static void AssertThrows<TEx>(Action action, string label) where TEx : Exception
        {
            try
            {
                action();
            }
            catch (TEx)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new Exception(string.Format("{0}: expected {1} but got {2}: {3}",
                    label, typeof(TEx).Name, ex.GetType().Name, ex.Message));
            }
            throw new Exception(string.Format("{0}: expected {1} but no exception was thrown",
                label, typeof(TEx).Name));
        }

        private static void RunTest(string name, Action test)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                test();
                sw.Stop();
                passed++;
                Console.WriteLine("  [PASS] {0} ({1} ms)", name, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                Console.WriteLine("  [FAIL] {0} ({1} ms): {2}", name, sw.ElapsedMilliseconds, ex.Message);
            }
        }

        // =====================================================================
        // Test 1: Verified §1.1 Wire Framing & Reply Checksum Vectors
        // =====================================================================
        private static void TestFrameVectors()
        {
            // Read SC2E_4A: 6E 51 86 CC A8 2E 80 00 4A 39
            byte[] readFrame = DdcFrames.BuildWriteFrame(DdcFrames.BuildRegReadPayload(0x2E80004A));
            AssertBytesEqual(
                new byte[] { 0x6E, 0x51, 0x86, 0xCC, 0xA8, 0x2E, 0x80, 0x00, 0x4A, 0x39 },
                readFrame, "Read SC2E_4A");

            // Write SC2E_4A = 0x00: 6E 51 87 CC A7 2E 80 00 4A 00 37
            byte[] writeFrame = DdcFrames.BuildWriteFrame(DdcFrames.BuildRegWritePayload(0x2E80004A, 0x00));
            AssertBytesEqual(
                new byte[] { 0x6E, 0x51, 0x87, 0xCC, 0xA7, 0x2E, 0x80, 0x00, 0x4A, 0x00, 0x37 },
                writeFrame, "Write SC2E_4A=00");

            // Reference framing check (never sent to hardware): 6E 51 84 CC 54 00 00 23
            byte[] refFrame = DdcFrames.BuildWriteFrame(new byte[] { 0xCC, 0x54, 0x00, 0x00 });
            AssertBytesEqual(
                new byte[] { 0x6E, 0x51, 0x84, 0xCC, 0x54, 0x00, 0x00, 0x23 },
                refFrame, "Reference frame vector");

            // Register reply val=0xFF: 6E 81 FF 40
            Assert(DdcFrames.IsValidRegReply(new byte[] { 0x6E, 0x81, 0xFF, 0x40 }), "Valid reg reply 0xFF");
            Assert(!DdcFrames.IsValidRegReply(new byte[] { 0x6E, 0x81, 0xFF, 0x41 }), "Bad checksum reg reply");
            Assert(!DdcFrames.IsValidRegReply(new byte[] { 0x6E, 0x88, 0x02, 0x00 }), "VCP header rejected as reg reply");

            // Live-captured VCP 0x10 reply: 6E 88 02 00 10 00 00 64 00 64 A4
            ushort maxV, curV;
            Assert(DdcFrames.IsValidVcpReply(
                new byte[] { 0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0xA4 },
                0x10, out maxV, out curV), "Live VCP 0x10 reply");
            Assert(maxV == 100 && curV == 100, "VCP 0x10 values");

            // Live-captured VCP 0xC6 (0x45CC), 0xC8 (0x5605), 0xC9 (0x0000), 0xFD (0x0074)
            Assert(DdcFrames.IsValidVcpReply(
                new byte[] { 0x6E, 0x88, 0x02, 0x00, 0xC6, 0x01, 0xFF, 0xFF, 0x45, 0xCC, 0xFA },
                0xC6, out maxV, out curV) && curV == 0x45CC, "Live VCP 0xC6 reply");
            Assert(DdcFrames.IsValidVcpReply(
                new byte[] { 0x6E, 0x88, 0x02, 0x00, 0xC8, 0x01, 0x00, 0x00, 0x56, 0x05, 0x2E },
                0xC8, out maxV, out curV) && curV == 0x5605, "Live VCP 0xC8 reply");
            Assert(DdcFrames.IsValidVcpReply(
                new byte[] { 0x6E, 0x88, 0x02, 0x00, 0xC9, 0x01, 0xFF, 0xFF, 0x00, 0x00, 0x7C },
                0xC9, out maxV, out curV) && curV == 0x0000, "Live VCP 0xC9 reply");
            Assert(DdcFrames.IsValidVcpReply(
                new byte[] { 0x6E, 0x88, 0x02, 0x00, 0xFD, 0x01, 0xFF, 0xFF, 0x00, 0x74, 0x3C },
                0xFD, out maxV, out curV) && curV == 0x0074, "Live VCP 0xFD reply");

            // Live-captured CC 36 panel string reply (30 bytes, checksum 0xD7)
            byte[] cc36 = new byte[] {
                0x6E, 0x9B,
                0x4D, 0x53, 0x54, 0x39, 0x55, 0x35, 0x5F, 0x50, 0x61, 0x6E, 0x65, 0x6C, 0x43, 0x4D,
                0x49, 0x4D, 0x32, 0x33, 0x36, 0x48, 0x47, 0x4A, 0x5F, 0x4C, 0x32, 0x31, 0x00, 0xD7
            };
            string panelId;
            Assert(DdcFrames.TryParsePanelIdReply(cc36, out panelId), "Live CC 36 reply parse");
            Assert(panelId == "MST9U5_PanelCMIM236HGJ_L21", "Live CC 36 ASCII mismatch: " + panelId);
        }

        // =====================================================================
        // Test 2: Central Command & Write Allowlist Policy Enforcement
        // =====================================================================
        private static void TestCommandPolicy()
        {
            // Forbidden I2C addresses (MStar ISP 0x92, SERDB 0xB2, EDID 0xA0)
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckI2cAddress(0x92), "I2C 0x92 ISP");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckI2cAddress(0xB2), "I2C 0xB2 SERDB");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckI2cAddress(0xA0), "I2C 0xA0 EDID");
            DdcCommandPolicy.CheckI2cAddress(0x6E);
            DdcCommandPolicy.CheckI2cAddress(0x6F);

            // Forbidden VCP Set (0x03) — especially 0xDC & 0xD6!
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0x03, 0xDC, 0x00, 0x01 }), "VCP Set 0xDC");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0x03, 0xD6, 0x00, 0x04 }), "VCP Set 0xD6");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0x03, 0x10, 0x00, 0x32 }), "VCP Set 0x10");

            // Forbidden vendor opcodes (CC 30, CC 54, 0xFB, arbitrary VCP Get)
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0xCC, 0x30, 0x01 }), "CC 30 black screen");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0xCC, 0x54, 0x00, 0x00 }), "CC 54 Table #2");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0xFB, 0x01, 0x00 }), "Opcode 0xFB");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(new byte[] { 0x01, 0xDC }), "Non-allowlisted VCP Get 0xDC");

            // Pre-shifted MCU-stall addresses (0x2E902Fxx) MUST be rejected!
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegReadPayload(0x2E902F4A)), "Pre-shifted read 2E902F4A");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegWritePayload(0x2E902F4A, 0x00)), "Pre-shifted write 2E902F4A");

            // Signature registers 0x48 / 0xB0 are READ-ONLY (writes rejected!)
            DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegReadPayload(DdcCommandPolicy.REG_SIG_48));
            DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegReadPayload(DdcCommandPolicy.REG_SIG_B0));
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegWritePayload(DdcCommandPolicy.REG_SIG_48, 0xFF)), "Write SC2E_48");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckPayload(DdcFrames.BuildRegWritePayload(DdcCommandPolicy.REG_SIG_B0, 0xFF)), "Write SC2E_B0");

            // Out-of-allowlist write values & masked-bit violations (§1.3)
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_STRENGTH, 0x7F, 0x00), "4A illegal value");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_FLOOR1, 0x01, 0xF5), "87 illegal floor");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_FLOOR2, 0xFE, 0xF5), "49 illegal floor");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_ENABLE, 0x41, 0x00), "8C modifies bit 0");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GAIN_LO, 0xF4, 0x03), "78 modifies low nibble");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GAIN_LO, 0xA3, 0x03), "78 illegal gain nibble 0xA");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GAIN_HI, 0x25, 0x24), "79 sets bit 0");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GAIN_HI, 0x04, 0x24), "79 modifies bit 5");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_PARAM2, 0x98, 0x80), "3E modifies high nibble");
            AssertThrows<PolicyViolationException>(() => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_PARAM2, 0x87, 0x80), "3E illegal low nibble 7");
        }

        // =====================================================================
        // Test 3: H1 Regression — Old Unbound Algorithm Fails; New Bound Read = 0 Errors / 100,000 Reads
        // =====================================================================
        private static void TestH1Regression()
        {
            // Part A: Demonstrate the old unbound ReadReg flaw under ReplayLastReply @ 30% drops
            var oldFake = new FakeMonitor(12345);
            oldFake.StaleMode = FakeStaleMode.ReplayLastReply;
            oldFake.WriteDropRate = 0.30;
            oldFake.SetModeRegistersDirectly(DimmingState.High); // 4A=FF, 8C=40, 78=F3, 79=24, 3E=88, 87=00, 49=00

            uint[] addrs = new uint[] {
                DdcCommandPolicy.REG_STRENGTH, DdcCommandPolicy.REG_ENABLE,
                DdcCommandPolicy.REG_GAIN_LO,  DdcCommandPolicy.REG_GAIN_HI,
                DdcCommandPolicy.REG_PARAM2,   DdcCommandPolicy.REG_FLOOR1
            };

            int oldWrongReads = 0;
            byte[] buf = new byte[8];
            for (int i = 0; i < 500; i++)
            {
                uint addr = addrs[i % addrs.Length];
                byte expected = oldFake.Regs[addr];
                byte[] req = DdcFrames.BuildRegReadPayload(addr);
                for (int att = 0; att < 16; att++)
                {
                    if (oldFake.WriteDdcPayload(req) && oldFake.ReadDdcRaw(buf) && DdcFrames.IsValidRegReply(buf))
                    {
                        if (buf[2] != expected) oldWrongReads++;
                        break;
                    }
                }
            }
            Assert(oldWrongReads > 50, "Expected old unbound algorithm to suffer many stale reads, got " + oldWrongReads);

            // Part B: Verify BOTH VcpBufferPrimer and AdaptiveProbeOrPrimeBufferPrimer get 0 wrong reads in 100,000 reads!
            IBufferPrimer[] primers = new IBufferPrimer[]
            {
                new VcpBufferPrimer(),
                new AdaptiveProbeOrPrimeBufferPrimer()
            };

            for (int p = 0; p < primers.Length; p++)
            {
                var fake = new FakeMonitor(9900 + p);
                fake.StaleMode = FakeStaleMode.ReplayLastReply;
                fake.WriteDropRate = 0.30;
                fake.ReadFailRate = 0.05;
                fake.SetModeRegistersDirectly(DimmingState.High);

                var engine = new DimmingEngine(primers[p], KnownFirmware.VerifiedProfiles, false, NoSleep);
                var deadline = new Deadline(30000);
                var stats = new OpStats();

                int wrong = 0;
                for (int i = 0; i < 100000; i++)
                {
                    uint addr = addrs[i % addrs.Length];
                    byte expected = fake.Regs[addr];
                    byte actual;
                    Assert(engine.TryReadRegBound(fake, addr, deadline, stats, out actual),
                        "Bound read failed on primer " + primers[p].Name + " iter " + i);
                    if (actual != expected) wrong++;
                }
                Assert(wrong == 0, string.Format("Primer {0} returned {1} stale reads out of 100,000!", primers[p].Name, wrong));
            }
        }

        // =====================================================================
        // Test 4: 10,000 Random SetMode/Toggle Ops @ 30% Drops in Both Stale Modes
        // =====================================================================
        private static void TestFuzz10000Transitions()
        {
            FakeStaleMode[] modes = new FakeStaleMode[]
            {
                FakeStaleMode.PointerNotReset,
                FakeStaleMode.ReplayLastReply
            };
            DimmingState[] targets = new DimmingState[]
            {
                DimmingState.Off, DimmingState.Low, DimmingState.Medium, DimmingState.High
            };

            for (int m = 0; m < modes.Length; m++)
            {
                var fake = new FakeMonitor(4242 + m);
                fake.StaleMode = modes[m];
                fake.WriteDropRate = 0.30;
                fake.ReadFailRate = 0.02;

                // Seed non-trivial preserved bits in masked registers to verify they are NEVER corrupted!
                fake.Regs[DdcCommandPolicy.REG_ENABLE]  = 0x25; // unrelated bits 0x25 (bit 6 = 0)
                fake.Regs[DdcCommandPolicy.REG_GAIN_LO] = 0x0B; // unrelated low nibble 0x0B
                fake.Regs[DdcCommandPolicy.REG_GAIN_HI] = 0xA4; // unrelated upper bits 0xA4 (HDR bits!)
                fake.Regs[DdcCommandPolicy.REG_PARAM2]  = 0xC0; // unrelated high nibble 0xC0

                var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
                var rng = new Random(777 + m);
                var stats = new OpStats();

                for (int i = 0; i < 5000; i++) // 5,000 per stale mode = 10,000 total transitions!
                {
                    var deadline = new Deadline(5000);
                    DimmingSnapshot snap;
                    DimmingState expected;

                    if ((i % 3) == 0)
                    {
                        DimmingState onTarget = (i % 2 == 0) ? DimmingState.High : DimmingState.Medium;
                        bool wasOn = fake.Regs[DdcCommandPolicy.REG_STRENGTH] != 0 && (fake.Regs[DdcCommandPolicy.REG_ENABLE] & 0x40) != 0;
                        expected = wasOn ? DimmingState.Off : onTarget;
                        snap = engine.Toggle(fake, onTarget, deadline, stats);
                    }
                    else
                    {
                        expected = targets[rng.Next(targets.Length)];
                        snap = engine.SetMode(fake, expected, deadline, stats);
                    }

                    Assert(snap.State == expected, string.Format("Mode {0} iter {1}: snap {2} != expected {3}", modes[m], i, snap.State, expected));
                    Assert(fake.GetExactHardwareState() == expected, string.Format("Mode {0} iter {1}: fake HW {2} != expected {3}", modes[m], i, fake.GetExactHardwareState(), expected));

                    // Verify unrelated masked bits were NEVER touched
                    Assert((fake.Regs[DdcCommandPolicy.REG_ENABLE] & 0xBF) == 0x25, "8C unrelated bits altered!");
                    Assert((fake.Regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) == 0x0B, "78 low nibble altered!");
                    Assert(fake.Regs[DdcCommandPolicy.REG_GAIN_HI] == 0xA4, "79 upper bits altered!");
                    Assert((fake.Regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) == 0xC0, "3E high nibble altered!");
                }
            }
        }

        // =====================================================================
        // Test 5: Firmware Gate Rejects Every Alternative Firmware Profile (0 Writes!)
        // =====================================================================
        private static void TestFirmwareGateNegativeProfiles()
        {
            Action<string, Action<FakeMonitor>> verifyRejected = delegate(string label, Action<FakeMonitor> mutate)
            {
                var fake = new FakeMonitor(100);
                mutate(fake);
                var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
                var stats = new OpStats();
                AssertThrows<FirmwareNotVerifiedException>(() =>
                    engine.SetMode(fake, DimmingState.High, new Deadline(3000), stats), label);
                Assert(fake.RegWriteAttempts == 0, label + ": expected 0 write attempts, got " + fake.RegWriteAttempts);
            };

            verifyRejected("Different VCP C9", f => f.VcpC9 = 0x0108);
            verifyRejected("Different VCP C8", f => f.VcpC8 = 0x1234);
            verifyRejected("Different VCP C6", f => f.VcpC6 = 0x9999);
            verifyRejected("Different VCP FD", f => f.VcpFD = 0x0075);
            verifyRejected("Different Panel String", f => f.PanelIdString = "MST9U5_OtherPanel_V2");
            verifyRejected("SC2E_48 != 0xFF", f => f.Regs[DdcCommandPolicy.REG_SIG_48] = 0x00);
            verifyRejected("SC2E_B0 != 0xFF", f => f.Regs[DdcCommandPolicy.REG_SIG_B0] = 0xAA);
            verifyRejected("SC2E_79 bit 0 == 1", f => f.Regs[DdcCommandPolicy.REG_GAIN_HI] = 0x25);

            // Verify allow_unknown_firmware skips ONLY VCP fingerprint (NEVER panel string or SC2E_48/B0!)
            var fOverrideOk = new FakeMonitor(101);
            fOverrideOk.VcpFD = 0x0075;
            var engOverride = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, true, NoSleep);
            var snap = engOverride.SetMode(fOverrideOk, DimmingState.High, new Deadline(3000), new OpStats());
            Assert(snap.State == DimmingState.High && engOverride.CachedGate.UsedUnverifiedOverride, "Override should allow different VCP fingerprint");

            var fOverrideBadPanel = new FakeMonitor(102);
            fOverrideBadPanel.PanelIdString = "WrongMonitorPanel";
            var engOverride2 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, true, NoSleep);
            AssertThrows<FirmwareNotVerifiedException>(() =>
                engOverride2.SetMode(fOverrideBadPanel, DimmingState.High, new Deadline(3000), new OpStats()),
                "Override MUST NOT skip panel string check");
            Assert(fOverrideBadPanel.RegWriteAttempts == 0, "Override bad panel issued writes!");
        }

        // =====================================================================
        // Test 6: Empty Firmware Allowlist Forces Strict Read-Only Mode (0 Writes!)
        // =====================================================================
        private static void TestEmptyAllowlistReadOnly()
        {
            var fake = new FakeMonitor(200);
            var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), new FirmwareFingerprint[0], false, NoSleep);
            var stats = new OpStats();

            // Status read MUST still succeed in read-only mode
            var snap = engine.ReadSnapshot(fake, new Deadline(3000), stats);
            Assert(snap.State == DimmingState.Off, "Status should succeed with empty allowlist");

            // Any write MUST throw FirmwareNotVerifiedException with 0 writes issued
            AssertThrows<FirmwareNotVerifiedException>(() =>
                engine.SetMode(fake, DimmingState.High, new Deadline(3000), stats), "Empty allowlist write");
            Assert(fake.RegWriteAttempts == 0, "Empty allowlist issued write attempts!");
        }

        // =====================================================================
        // Test 7: Deadline Enforcement Under Permanent Hang (Real Wall-Clock Bound)
        // =====================================================================
        private static void TestDeadlineEnforcement()
        {
            var fake = new FakeMonitor(300);
            fake.HangAfterNOps = 2;
            // Use real Thread.Sleep here so we verify wall-clock deadline + <= 500ms margin!
            var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, null);

            var sw = Stopwatch.StartNew();
            AssertThrows<DdcTimeoutException>(() =>
                engine.ReadSnapshot(fake, new Deadline(350), new OpStats()), "Hung ReadSnapshot");
            sw.Stop();
            Assert(sw.ElapsedMilliseconds <= 850, "ReadSnapshot exceeded deadline + 500ms: " + sw.ElapsedMilliseconds + "ms");

            var fake2 = new FakeMonitor(301);
            fake2.HangAfterNOps = 0;
            var sw2 = Stopwatch.StartNew();
            AssertThrows<DdcTimeoutException>(() =>
                engine.SetMode(fake2, DimmingState.High, new Deadline(350), new OpStats()), "Hung SetMode gate");
            sw2.Stop();
            Assert(sw2.ElapsedMilliseconds <= 850, "SetMode gate exceeded deadline + 500ms: " + sw2.ElapsedMilliseconds + "ms");
        }

        // =====================================================================
        // Test 8: Transactional Rollback (Clean Rollback + Permanent Hang PartialState)
        // =====================================================================
        private static void TestRollbackOnFailure()
        {
            // Part A: Transient single-register failure on each of the 6 changed registers in Off -> High
            // Rollback MUST cleanly restore FakeMonitor back to Off!
            uint[] changedInOffToHigh = new uint[]
            {
                DdcCommandPolicy.REG_STRENGTH,
                DdcCommandPolicy.REG_ENABLE,
                DdcCommandPolicy.REG_GAIN_LO,
                DdcCommandPolicy.REG_PARAM2,
                DdcCommandPolicy.REG_FLOOR1,
                DdcCommandPolicy.REG_FLOOR2
            };

            for (int i = 0; i < changedInOffToHigh.Length; i++)
            {
                var fake = new FakeMonitor(500 + i);
                fake.ForceWriteFailAddress = changedInOffToHigh[i];
                var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);

                // Gate + pre-read succeed; failing register hits deadline; rollback restores Off cleanly!
                AssertThrows<DdcTimeoutException>(() =>
                    engine.SetMode(fake, DimmingState.High, new Deadline(40), new OpStats()),
                    "Transient fail on reg #" + i);

                Assert(fake.GetExactHardwareState() == DimmingState.Off,
                    "Expected clean rollback to Off after failure on reg #" + i + ", got " + fake.GetExactHardwareState());
            }

            // Part B: Permanent cable unplug/hang immediately after write N (N = 1..6)
            // Monitor becomes unreachable -> MUST throw PartialStateException (or complete if N=6 landed cleanly)
            for (int n = 1; n <= 6; n++)
            {
                var fake = new FakeMonitor(600 + n);
                fake.HangAfterRegWriteCount = n;
                var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
                engine.RollbackBudgetMs = 40;
                engine.PostRollbackMeasureBudgetMs = 30;

                try
                {
                    engine.SetMode(fake, DimmingState.High, new Deadline(60), new OpStats());
                    // Only acceptable if all 6 writes landed and monitor ended in High
                    Assert(fake.GetExactHardwareState() == DimmingState.High, "Succeeded without reaching High at N=" + n);
                }
                catch (PartialStateException)
                {
                    // Expected when monitor permanently hangs mid-transaction
                }
            }
        }

        // =====================================================================
        // Test 9: DecodeState Across All 4 Real Modes, HDR SC2E_79 Variance, & Hybrid States
        // =====================================================================
        private static void TestDecodeState()
        {
            Assert(DimmingEngine.DecodeState(0x00, 0x00, 0x03, 0x24, 0x80, 0xF5, 0xF5) == DimmingState.Off, "Real Off");
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0x83, 0x24, 0x81, 0xF5, 0xF5) == DimmingState.Low, "Real Low");
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xB3, 0x24, 0x86, 0x00, 0x00) == DimmingState.Medium, "Real Medium");
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xF3, 0x24, 0x88, 0x00, 0x00) == DimmingState.High, "Real High");

            // HDR / dynamic upper bits on SC2E_79 (bits 2, 5, 7 changing) MUST still decode cleanly!
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xF3, 0xA0, 0x88, 0x00, 0x00) == DimmingState.High, "High with SC2E_79=0xA0");

            // Half-written / mismatched floors / inconsistent gain MUST decode as Unknown
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xF3, 0x24, 0x88, 0x00, 0xF5) == DimmingState.Unknown, "Mismatched floors 87/49");
            Assert(DimmingEngine.DecodeState(0xFF, 0x00, 0xF3, 0x24, 0x88, 0x00, 0x00) == DimmingState.Unknown, "4A=FF but 8C bit6=0");
            Assert(DimmingEngine.DecodeState(0x00, 0x40, 0x03, 0x24, 0x80, 0xF5, 0xF5) == DimmingState.Unknown, "4A=00 but 8C bit6=1");
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xF3, 0x25, 0x88, 0x00, 0x00) == DimmingState.Unknown, "SC2E_79 bit0=1 (gain=31)");
            Assert(DimmingEngine.DecodeState(0xFF, 0x40, 0xF3, 0x24, 0x86, 0x00, 0x00) == DimmingState.Unknown, "High gain + Med param2");
        }

        // =====================================================================
        // Test 10: DP AUX >16-Byte Burst Truncation Bug Regression (CC 36)
        // =====================================================================
        private static void TestDpAux16ByteChunkedPanelId()
        {
            var fake = new FakeMonitor(808);
            fake.SimulateDpAux16ByteBug = true;
            fake.WriteDropRate = 0.25;
            var engine = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);

            string panelId;
            Assert(engine.TryReadPanelId(fake, new Deadline(3000), new OpStats(), out panelId),
                "Chunked 16+16 CC 36 read failed under DP AUX 16-byte burst constraint");
            Assert(panelId == KnownFirmware.ExpectedPanelSubstring,
                "Unexpected chunked panel ID: " + panelId);
        }

        // =====================================================================
        // Test 11: OperationResult Error Kinds & Safety Abort Classification (Phase 2)
        // =====================================================================
        private static void TestOperationResultErrorKinds()
        {
            var rNotFound = OperationResult.FromException(new MonitorNotFoundException("gone"), "", "", null, new OpStats());
            Assert(!rNotFound.Success && rNotFound.ErrorKind == OperationErrorKind.MonitorNotFound && !rNotFound.IsSafetyAbort, "MonitorNotFound");

            var rFw = OperationResult.FromException(new FirmwareNotVerifiedException("bad fw", null), "AMD", "DP", null, new OpStats());
            Assert(!rFw.Success && rFw.ErrorKind == OperationErrorKind.FirmwareNotVerified && rFw.IsSafetyAbort, "FirmwareNotVerified safety abort");

            var rPol = OperationResult.FromException(new PolicyViolationException("bad cmd"), "AMD", "DP", null, new OpStats());
            Assert(!rPol.Success && rPol.ErrorKind == OperationErrorKind.PolicyViolation && rPol.IsSafetyAbort, "PolicyViolation safety abort");

            var rTo = OperationResult.FromException(new DdcTimeoutException("timeout"), "AMD", "DP", null, new OpStats());
            Assert(!rTo.Success && rTo.ErrorKind == OperationErrorKind.Timeout && !rTo.IsSafetyAbort, "Timeout");

            var snap = new DimmingSnapshot(DimmingState.Unknown, "AMD", "DP", 0xFF, 0x00, 0x03, 0x24, 0x80, 0xF5, 0xF5);
            var rPart = OperationResult.FromException(new PartialStateException("partial", snap), "AMD", "DP", null, new OpStats());
            Assert(!rPart.Success && rPart.ErrorKind == OperationErrorKind.PartialState && rPart.IsSafetyAbort && rPart.Snapshot == snap, "PartialState carries snapshot");
        }

        // =====================================================================
        // Test 12: SessionManager Persistent Reuse & Gate Caching (Phase 2)
        // =====================================================================
        private static void TestSessionManagerReuseAndGateCaching()
        {
            var fake = new FakeMonitor(910);
            int openCalls = 0;
            using (var mgr = new SessionManager(
                delegate() { openCalls++; return fake; },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                var r1 = mgr.Toggle(DimmingState.High);
                Assert(r1.Success && r1.State == DimmingState.High, "Toggle #1 -> High");
                Assert(openCalls == 1 && mgr.SessionOpenCount == 1, "Opened once");
                int opsAfterFirst = fake.TotalOps;

                var r2 = mgr.Toggle(DimmingState.High);
                Assert(r2.Success && r2.State == DimmingState.Off, "Toggle #2 -> Off");
                Assert(openCalls == 1, "Session MUST stay open across toggles");

                // Second toggle should skip firmware gate and therefore use significantly fewer DDC ops
                int opsSecond = fake.TotalOps - opsAfterFirst;
                Assert(opsSecond < opsAfterFirst, string.Format("Expected cached gate to cut ops ({0} vs {1})", opsSecond, opsAfterFirst));

                var rProbe = mgr.ProbeReadOnly();
                Assert(rProbe.Success && rProbe.GateResult != null && rProbe.GateResult.Passed, "ProbeReadOnly returns GateResult");
            }
        }

        // =====================================================================
        // Test 13: SessionManager Invalidation on 3 Transport Faults & Explicit Invalidate (Phase 2)
        // =====================================================================
        private static void TestSessionManagerInvalidation()
        {
            FakeMonitor currentFake = null;
            int openCalls = 0;
            using (var mgr = new SessionManager(
                delegate()
                {
                    openCalls++;
                    currentFake = new FakeMonitor(920 + openCalls);
                    return currentFake;
                },
                allow =>
                {
                    var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep);
                    eng.RollbackBudgetMs = 30;
                    eng.PostRollbackMeasureBudgetMs = 20;
                    return eng;
                },
                false, null))
            {
                Assert(mgr.GetStatus().Success && openCalls == 1, "Initial status opens session #1");

                // Explicit invalidation (DisplaySettingsChanged / Resume) forces reopen on next call
                mgr.Invalidate("DisplaySettingsChanged");
                Assert(mgr.GetStatus().Success && openCalls == 2, "Explicit Invalidate forces session #2");

                // Now hang session #2 and verify 3 consecutive transport failures trigger auto-reopen on call #4!
                currentFake.HangAfterNOps = 0;
                // Override status deadline briefly via short hang? No, wait: HangAfterNOps=0 fails immediately on NoSleep?
                // Wait: Deadline uses real Stopwatch! Let's just verify MonitorNotFound invalidates immediately AND
                // test consecutive failure threshold with a short custom throw in factory/read!
                // Wait: instead of burning 3 x 4.5s = 13.5s waiting on DefaultStatusDeadlineMs, let's test
                // throwing DdcProtocolException directly via a faulting IDdcSession wrapper?
                // Even better: wrap FakeMonitor so ReadDdcRaw throws DdcProtocolException on demand -> instant!
            }

            // Instant deterministic test of 3 consecutive transport failures -> auto-reopen on 4th call!
            int opens2 = 0;
            FaultingSession activeFaulting = null;
            using (var mgr = new SessionManager(
                delegate()
                {
                    opens2++;
                    activeFaulting = new FaultingSession(new FakeMonitor(950 + opens2));
                    return activeFaulting;
                },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                Assert(mgr.GetStatus().Success && opens2 == 1, "Healthy call opens session #1");

                // Trigger 3 consecutive transport protocol errors
                activeFaulting.ThrowProtocolError = true;
                var f1 = mgr.GetStatus(); Assert(!f1.Success && f1.ErrorKind == OperationErrorKind.ProtocolError && opens2 == 1, "Fail #1 keeps session");
                var f2 = mgr.GetStatus(); Assert(!f2.Success && f2.ErrorKind == OperationErrorKind.ProtocolError && opens2 == 1, "Fail #2 keeps session");
                var f3 = mgr.GetStatus(); Assert(!f3.Success && f3.ErrorKind == OperationErrorKind.ProtocolError && opens2 == 1, "Fail #3 closes session");

                // 4th call MUST automatically reopen a brand-new healthy session (#2)!
                var recovered = mgr.GetStatus();
                Assert(recovered.Success && opens2 == 2, "4th call after 3 transport failures must reopen session #2");
            }
        }

        private sealed class FaultingSession : IDdcSession
        {
            private readonly IDdcSession inner;
            public bool ThrowProtocolError = false;
            public FaultingSession(IDdcSession inner) { this.inner = inner; }
            public string GpuVendor { get { return inner.GpuVendor; } }
            public string Connector { get { return inner.Connector; } }
            public string EdidModel { get { return inner.EdidModel; } }
            public bool WriteDdcPayload(byte[] payload)
            {
                if (ThrowProtocolError) throw new DdcProtocolException("Simulated bus fault");
                return inner.WriteDdcPayload(payload);
            }
            public bool ReadDdcRaw(byte[] recvBuf)
            {
                if (ThrowProtocolError) throw new DdcProtocolException("Simulated bus fault");
                return inner.ReadDdcRaw(recvBuf);
            }
            public void Dispose() { inner.Dispose(); }
        }

        // =====================================================================
        // Test 14: Rolling DiagnosticsLog Rotation & Tail Retrieval (Phase 2)
        // =====================================================================
        private static void TestRollingDiagnosticsLog()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "XiaomiDimmingTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string logPath = Path.Combine(tmpDir, "log.txt");
                var log = new DiagnosticsLog(logPath, 2048); // 2 KB cap to verify rotation cleanly
                for (int i = 0; i < 60; i++)
                    log.Info("Entry #" + i + " padding_0123456789_0123456789_0123456789");

                Assert(File.Exists(logPath), "log.txt must exist");
                Assert(File.Exists(logPath + ".old"), "log.txt.old must be created on rotation");

                string[] tail = log.GetLastLines(5);
                Assert(tail.Length == 5, "GetLastLines(5) count");
                Assert(tail[4].IndexOf("Entry #59", StringComparison.Ordinal) >= 0, "Last line must be Entry #59");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        // =====================================================================
        // Test 15: NVAPI Checksum-Validated Read Address Latching (Phase 2)
        // =====================================================================
        private static void TestNvapiReadAddressLatching()
        {
            var sel = new NvapiReadAddrSelector();
            byte[] validVcp = new byte[] { 0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0xA4 };
            byte[] garbageStartingWith6E = new byte[] { 0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0x00 }; // bad chk

            // Step 1: Garbage starting with 0x6E on both addresses MUST NOT latch either address!
            byte[] buf = new byte[11];
            bool ok1 = sel.ReadWithProbe(buf, delegate(byte addr, byte[] dest)
            {
                Array.Copy(garbageStartingWith6E, 0, dest, 0, 11);
                return true;
            });
            Assert(ok1 && sel.LatchedAddress == 0, "Garbage starting with 0x6E must NEVER latch an address");

            // Step 2: 0x6F returns garbage, 0x6E returns checksum-valid VCP reply -> MUST latch 0x6E!
            bool ok2 = sel.ReadWithProbe(buf, delegate(byte addr, byte[] dest)
            {
                Array.Copy(addr == 0x6E ? validVcp : garbageStartingWith6E, 0, dest, 0, 11);
                return true;
            });
            Assert(ok2 && sel.LatchedAddress == 0x6E, "Expected 0x6E latch after checksum-valid reply");

            // Step 3: Subsequent reads MUST call ONLY 0x6E (never probe 0x6F again!)
            int calls6F = 0, calls6E = 0;
            sel.ReadWithProbe(buf, delegate(byte addr, byte[] dest)
            {
                if (addr == 0x6F) calls6F++;
                if (addr == 0x6E) calls6E++;
                Array.Copy(validVcp, 0, dest, 0, 11);
                return true;
            });
            Assert(calls6F == 0 && calls6E == 1, "Latched selector must only read from 0x6E");
        }

        // =====================================================================
        // Test 16: CLI Exit Codes (0, 2, 3, 4, 5, 6) & Probe / --json Output (Phase 3)
        // =====================================================================
        private static void TestCliExitCodesAndProbeJson()
        {
            var settings = new AppSettings();
            var swOut = new StringWriter();
            var swErr = new StringWriter();

            // Exit code 2: usage / unknown command / unknown option
            int rcUsage = CliRunner.Run(new string[] { "boguscmd" }, settings, null, swOut, swErr, null);
            Assert(rcUsage == 2, "Unknown command expected exit 2, got " + rcUsage);
            int rcOpt = CliRunner.Run(new string[] { "status", "--unknown" }, settings, null, swOut, swErr, null);
            Assert(rcOpt == 2, "Unknown flag expected exit 2, got " + rcOpt);

            // Exit code 0: --help
            int rcHelp = CliRunner.Run(new string[] { "--help" }, settings, null, swOut, swErr, null);
            Assert(rcHelp == 0, "--help expected exit 0, got " + rcHelp);

            // Exit code 0: probe --fake and probe --fake --json (strictly read-only, 0 writes!)
            var fake = new FakeMonitor(1601);
            using (var mgr = new SessionManager(
                delegate() { return fake; },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                var pOut = new StringWriter();
                var pErr = new StringWriter();
                int rcProbe = CliRunner.Run(new string[] { "probe" }, settings, mgr, pOut, pErr, null);
                Assert(rcProbe == 0, "probe expected exit 0, got " + rcProbe);
                Assert(fake.RegWriteAttempts == 0, "probe MUST be 100% read-only (0 writes)");
                string pText = pOut.ToString();
                Assert(pText.IndexOf("MST9U5_PanelCMIM236HGJ_L21", StringComparison.Ordinal) >= 0, "probe must print panel ID");
                Assert(pText.IndexOf("0x0000", StringComparison.Ordinal) >= 0 && pText.IndexOf("0x5605", StringComparison.Ordinal) >= 0, "probe must print VCP C9/C8");
                Assert(pText.IndexOf("PASS (writes permitted)", StringComparison.Ordinal) >= 0, "probe must print gate verdict");

                var jOut = new StringWriter();
                var jErr = new StringWriter();
                int rcJson = CliRunner.Run(new string[] { "probe", "--json" }, settings, mgr, jOut, jErr, null);
                Assert(rcJson == 0, "probe --json expected exit 0, got " + rcJson);
                string jText = jOut.ToString().Trim();
                Assert(jText.StartsWith("{") && jText.EndsWith("}"), "JSON output must be wrapped in braces");
                Assert(jText.IndexOf("\"success\":true", StringComparison.Ordinal) >= 0, "JSON success=true");
                Assert(jText.IndexOf("\"panelId\":\"MST9U5_PanelCMIM236HGJ_L21\"", StringComparison.Ordinal) >= 0, "JSON panelId");
                Assert(jText.IndexOf("\"rawC9Hex\":\"6E 88 02 00 C9", StringComparison.Ordinal) >= 0, "JSON rawC9Hex");
                Assert(jText.IndexOf("\"rawPanelHex\":\"6E 9B 4D 53 54", StringComparison.Ordinal) >= 0, "JSON rawPanelHex");

                // Write command notifies tray callback
                bool notified = false;
                int rcHigh = CliRunner.Run(new string[] { "high" }, settings, mgr, new StringWriter(), new StringWriter(), () => notified = true);
                Assert(rcHigh == 0 && notified && fake.GetExactHardwareState() == DimmingState.High, "high command failed");
            }

            // Exit code 3: MonitorNotFound
            using (var mgrNotFound = new SessionManager(
                delegate() { throw new MonitorNotFoundException("Not connected"); },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                int rc3 = CliRunner.Run(new string[] { "status", "--json" }, settings, mgrNotFound, new StringWriter(), new StringWriter(), null);
                Assert(rc3 == 3, "MonitorNotFound expected exit 3, got " + rc3);
            }

            // Exit code 4: FirmwareNotVerified
            var fakeBadFw = new FakeMonitor(1602);
            fakeBadFw.VcpFD = 0x1234;
            using (var mgrBadFw = new SessionManager(
                delegate() { return fakeBadFw; },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                int rc4 = CliRunner.Run(new string[] { "high" }, settings, mgrBadFw, new StringWriter(), new StringWriter(), null);
                Assert(rc4 == 4 && fakeBadFw.RegWriteAttempts == 0, "FirmwareNotVerified expected exit 4 with 0 writes, got " + rc4);
            }

            // Exit code 5: Protocol / Timeout error
            var faulting = new FaultingSession(new FakeMonitor(1603));
            faulting.ThrowProtocolError = true;
            using (var mgrProto = new SessionManager(
                delegate() { return faulting; },
                allow => new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep),
                false, null))
            {
                int rc5 = CliRunner.Run(new string[] { "status" }, settings, mgrProto, new StringWriter(), new StringWriter(), null);
                Assert(rc5 == 5, "ProtocolError expected exit 5, got " + rc5);
            }

            // Exit code 6: PartialState error
            Assert(CliRunner.ExitCodeForError(OperationErrorKind.PartialState) == 6, "PartialState exit code must be 6");
            var fakeHang = new FakeMonitor(1604);
            fakeHang.HangAfterRegWriteCount = 2;
            using (var mgrPartial = new SessionManager(
                delegate() { return fakeHang; },
                allow =>
                {
                    var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, allow, NoSleep);
                    eng.RollbackBudgetMs = 30;
                    eng.PostRollbackMeasureBudgetMs = 20;
                    return eng;
                },
                false, null))
            {
                int rc6 = CliRunner.Run(new string[] { "high" }, settings, mgrPartial, new StringWriter(), new StringWriter(), null);
                Assert(rc6 == 6, "PartialState hang expected exit 6, got " + rc6);
            }
        }

        // =====================================================================
        // Test 17: AppSettings Defaults & Config Persistence (Phase 3)
        // =====================================================================
        private static void TestAppSettingsRoundTrip()
        {
            string tmpPath = Path.Combine(Path.GetTempPath(), "XiaomiCfg_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var def = new AppSettings();
                Assert(def.HotkeyId == "CtrlAltF11", "Default hotkey must be CtrlAltF11 (AltGr-safe)");
                Assert(!def.EnforceMode && !def.AllowUnknownFirmware && !def.ShowNotifications, "Safe defaults");
                Assert(def.LeftClick == LeftClickAction.Toggle, "Default left-click is Toggle");

                def.HotkeyId = "CtrlAltF9";
                def.ToggleTarget = DimmingState.Medium;
                def.Theme = ThemeMode.Light;
                def.EnforceMode = true;
                def.DesiredMode = DimmingState.Medium;
                def.LeftClick = LeftClickAction.Menu;
                def.AllowUnknownFirmware = true;
                def.SaveTo(tmpPath);

                var loaded = AppSettings.LoadFrom(tmpPath);
                Assert(loaded.HotkeyId == "CtrlAltF9", "Loaded hotkey");
                Assert(loaded.ToggleTarget == DimmingState.Medium, "Loaded target");
                Assert(loaded.Theme == ThemeMode.Light, "Loaded theme");
                Assert(loaded.EnforceMode && loaded.DesiredMode == DimmingState.Medium, "Loaded enforce/desired");
                Assert(loaded.LeftClick == LeftClickAction.Menu, "Loaded left_click");
                Assert(loaded.AllowUnknownFirmware, "Loaded allow_unknown_firmware");

                def.ToggleTarget = DimmingState.Low;
                def.SaveTo(tmpPath);
                var loadedLow = AppSettings.LoadFrom(tmpPath);
                Assert(loadedLow.ToggleTarget == DimmingState.Low, "Loaded target Low");
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        // =====================================================================
        // Test 18: MT9800 180Hz VSync ISR Bank-Race Consensus Guard
        // =====================================================================
        private static void TestVsyncIsrBankRaceGuard()
        {
            // A: Exact Status #19 reproduction — one-shot SC2E_4A = 0x2E glitch during ReadSnapshot
            var fakeA = new FakeMonitor(1801);
            fakeA.OneShotReadGlitchAddr = DdcCommandPolicy.REG_STRENGTH;
            fakeA.OneShotReadGlitchVal = 0x2E;
            var engA = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            var snapA = engA.ReadSnapshot(fakeA, new Deadline(3000), new OpStats());
            Assert(snapA.State == DimmingState.Off && snapA.R4A == 0x00,
                "ReadSnapshot must recover from one-shot 4A=0x2E VSync ISR bank glitch, got " + snapA.FormatRegisters());

            // B: One-shot SC2E_48 = 0x2E glitch during EvaluateFirmwareGate
            var fakeB = new FakeMonitor(1802);
            fakeB.OneShotReadGlitchAddr = DdcCommandPolicy.REG_SIG_48;
            fakeB.OneShotReadGlitchVal = 0x2E;
            var engB = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            var gateB = engB.EvaluateFirmwareGate(fakeB, new Deadline(3000), new OpStats());
            Assert(gateB.Passed && gateB.Sig48 == 0xFF,
                "EvaluateFirmwareGate must recover from one-shot SC2E_48 ISR bank glitch");

            // C: One-shot SC2E_78 = 0x0A (corrupted preserved low nibble 0xA instead of 0x3!) during SetMode(High)
            // Consensus guard MUST detect mismatch, re-read 0x03 twice, and write 0xF3 (NEVER 0xFA)!
            var fakeC = new FakeMonitor(1803);
            var engC = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            // Warm gate first so the glitch fires specifically during SetMode pre-read of SC2E_78
            var preGate = engC.EvaluateFirmwareGate(fakeC, new Deadline(3000), new OpStats());
            Assert(preGate.Passed, "Warm gate failed");

            fakeC.OneShotReadGlitchAddr = DdcCommandPolicy.REG_GAIN_LO;
            fakeC.OneShotReadGlitchVal = 0x0A; // Same high nibble 0x0 (looks like valid Off!), corrupted low nibble 0xA!
            var snapC = engC.SetMode(fakeC, DimmingState.High, new Deadline(3000), new OpStats());
            Assert(snapC.State == DimmingState.High, "SetMode(High) failed after SC2E_78 ISR glitch");
            Assert(fakeC.Regs[DdcCommandPolicy.REG_GAIN_LO] == 0xF3,
                string.Format("CRITICAL: Masked RMW corrupted preserved low nibble! Expected 0xF3, got 0x{0:X2}",
                    fakeC.Regs[DdcCommandPolicy.REG_GAIN_LO]));
        }

        // =====================================================================
        // Test 19: WarmStatus Read-Only Pre-Warming & Burst-Write Verification
        // =====================================================================
        private static void TestWarmStatusAndBurstWrite()
        {
            var fake = new FakeMonitor(1901)
            {
                WriteDropRate = 0.30,
                StaleMode = FakeStaleMode.ReplayLastReply
            };
            var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);

            // WarmStatus must be strictly read-only (0 writes) and cache a passed firmware gate
            var warmSnap = eng.WarmStatus(fake, new Deadline(5000), new OpStats());
            Assert(warmSnap.State == DimmingState.Off, "WarmStatus should read Off");
            Assert(fake.RegWriteAttempts == 0, "WarmStatus MUST perform 0 hardware writes, did " + fake.RegWriteAttempts);
            Assert(eng.CachedGate != null && eng.CachedGate.Passed, "WarmStatus must cache passed firmware gate");

            // First Toggle after WarmStatus must succeed with 30% packet drops and exact target registers
            var st1 = new OpStats();
            var t1 = eng.Toggle(fake, DimmingState.High, new Deadline(5000), st1);
            Assert(t1.State == DimmingState.High, "First toggle after WarmStatus failed");
            Assert(fake.Regs[DdcCommandPolicy.REG_STRENGTH] == 0xFF &&
                   fake.Regs[DdcCommandPolicy.REG_ENABLE] == 0x40 &&
                   fake.Regs[DdcCommandPolicy.REG_GAIN_LO] == 0xF3 &&
                   fake.Regs[DdcCommandPolicy.REG_PARAM2] == 0x88 &&
                   fake.Regs[DdcCommandPolicy.REG_FLOOR1] == 0x00 &&
                   fake.Regs[DdcCommandPolicy.REG_FLOOR2] == 0x00,
                "Burst write did not leave exact High register state");

            // Even after preserved bits are cached in session, a one-shot ISR glitch on a masked
            // register (corrupting preserved nibble) must still trigger consensus re-read and NOT corrupt hardware
            fake.WriteDropRate = 0.0;
            fake.OneShotReadGlitchAddr = DdcCommandPolicy.REG_GAIN_LO;
            fake.OneShotReadGlitchVal = 0xFA; // corrupted preserved low nibble 0xA vs cached 0x3
            var t2 = eng.SetMode(fake, DimmingState.Off, new Deadline(5000), new OpStats());
            Assert(t2.State == DimmingState.Off, "SetMode(Off) failed after cached-session ISR glitch");
            Assert(fake.Regs[DdcCommandPolicy.REG_GAIN_LO] == 0x03,
                string.Format("CRITICAL: Cached consensus missed ISR glitch! Expected 0x03, got 0x{0:X2}",
                    fake.Regs[DdcCommandPolicy.REG_GAIN_LO]));
        }

        // =====================================================================
        // Test 20: EDID Decoder (XMI27B2 / XMIB015) & Read-Only Gate for XMIB015
        // =====================================================================
        private static void TestEdidModelsAndXmib015ReadOnly()
        {
            byte[] edid27b2 = new byte[128];
            edid27b2[0] = 0x00; edid27b2[1] = 0xFF; edid27b2[2] = 0xFF; edid27b2[3] = 0xFF;
            edid27b2[4] = 0xFF; edid27b2[5] = 0xFF; edid27b2[6] = 0xFF; edid27b2[7] = 0x00;
            edid27b2[8] = 0x61; edid27b2[9] = 0xA9; edid27b2[10] = 0xB2; edid27b2[11] = 0x27;
            Assert(EdidVerifier.FormatPnpId(edid27b2) == "XMI27B2", "Expected XMI27B2");
            Assert(EdidVerifier.MatchSupportedModel(edid27b2) == "XMI27B2", "MatchSupportedModel XMI27B2 failed");

            byte[] edidB015 = (byte[])edid27b2.Clone();
            edidB015[10] = 0x15; edidB015[11] = 0xB0;
            Assert(EdidVerifier.FormatPnpId(edidB015) == "XMIB015", "Expected XMIB015");
            Assert(EdidVerifier.MatchSupportedModel(edidB015) == "XMIB015", "MatchSupportedModel XMIB015 failed");

            byte[] edidOther = (byte[])edid27b2.Clone();
            edidOther[10] = 0x99; edidOther[11] = 0x99;
            Assert(EdidVerifier.FormatPnpId(edidOther) == "XMI9999", "Expected XMI9999 diagnostic decode");
            Assert(EdidVerifier.MatchSupportedModel(edidOther) == null, "Unknown Xiaomi product must not match");

            // XMIB015 (Redmi G Pro 27 CN, 1.0.12 / 1.0.19) is verified in VerifiedProfiles and must pass the gate & switch cleanly
            var fakeCn = new FakeMonitor(2001) { EdidModel = "XMIB015" };
            var engCn = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);

            var gateCn = engCn.EvaluateFirmwareGate(fakeCn, new Deadline(3000), new OpStats());
            Assert(gateCn.Passed && gateCn.EdidModel == "XMIB015" && gateCn.MatchedProfileName == "Redmi G Pro 27 1.0.12 / 1.0.19",
                "XMIB015 must pass verified firmware gate");
            var snapCn = engCn.SetMode(fakeCn, DimmingState.High, new Deadline(3000), new OpStats());
            Assert(snapCn.State == DimmingState.High, "XMIB015 SetMode(High) must succeed");

            // Unrecognized EDID model MUST still fail default write gate (read-only, 0 writes) even if VCP/panel match
            var fakeUnk = new FakeMonitor(2002) { EdidModel = "XMI9999" };
            var engUnk = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);

            var gateUnk = engUnk.EvaluateFirmwareGate(fakeUnk, new Deadline(3000), new OpStats());
            Assert(!gateUnk.Passed && gateUnk.EdidModel == "XMI9999", "Unknown EDID must fail default write gate");
            bool blocked = false;
            try { engUnk.SetMode(fakeUnk, DimmingState.High, new Deadline(3000), new OpStats()); }
            catch (FirmwareNotVerifiedException) { blocked = true; }
            Assert(blocked && fakeUnk.RegWriteAttempts == 0, "Unknown EDID writes must be blocked by default with 0 writes issued");

            // With explicit allow_unknown_firmware=true escape hatch, unknown EDID can test writes (still panel+SC2E gated)
            var engUnkOverride = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, true, NoSleep);
            var snapOverride = engUnkOverride.SetMode(fakeUnk, DimmingState.High, new Deadline(3000), new OpStats());
            Assert(snapOverride.State == DimmingState.High && engUnkOverride.CachedGate.UsedUnverifiedOverride,
                "Override mode should allow testing once panel + SC2E sanity pass");
        }

        // =====================================================================
        // Test 21: OSD-Off Backlight Mode Handoff (RIU 0x042C bit 2 + SC2E_4B)
        // =====================================================================
        private static void TestOsdOffBacklightModeHandoff()
        {
            // A. Policy enforcement: SC2E_4B minimum 0x10 and RIU 0x042C bit-2-only mask
            AssertThrows<PolicyViolationException>(
                () => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x00, 0xFF),
                "SC2E_4B = 0x00 black screen must be blocked");
            AssertThrows<PolicyViolationException>(
                () => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x0F, 0xFF),
                "SC2E_4B = 0x0F below LUT floor must be blocked");
            DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x10, 0xFF);
            DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x7A, 0xFF);
            DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0xFF, 0x7A);

            AssertThrows<PolicyViolationException>(
                () => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF0, 0xF1),
                "RIU 0x042C modifying bit 0 must be blocked");
            AssertThrows<PolicyViolationException>(
                () => DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xFD, 0xF1),
                "RIU 0x042C modifying bit 3 must be blocked");
            DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF5, 0xF1);
            DdcCommandPolicy.CheckWrite(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF1, 0xF5);

            // B. Firmware LUT exact vectors
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(-5) == 0x10, "LUT clamp <0");
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(0) == 0x10, "LUT 0%");
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(50) == 0x7A, "LUT 50% (live-verified 0x7A)");
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(100) == 0xFF, "LUT 100% (live-verified 0xFF)");
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(120) == 0xFF, "LUT clamp >100");
            Assert(DdcCommandPolicy.ComputeLdGlobalStrength(55) == 0x87, "LUT 55% midpoint interpolation");

            // C. OSD-Off monitor (0x042C = 0xF1 bit2=0, stale SC2E_4B = 0xFF, Brightness = 50):
            //    SetMode(High) must sync SC2E_4B -> 0x7A, set 0x042C -> 0xF5 (bit2=1), switch to High;
            //    SetMode(Medium) keeps 0x042C = 0xF5; SetMode(Off) restores 0x042C -> 0xF1 (bit2=0)!
            var fakeOff = new FakeMonitor(2101)
            {
                VcpBrightness = 50,
                WriteDropRate = 0.25,
                StaleMode = FakeStaleMode.ReplayLastReply
            };
            fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;
            fakeOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF;

            var engOff = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            var sHigh = engOff.SetMode(fakeOff, DimmingState.High, new Deadline(5000), new OpStats());
            Assert(sHigh.State == DimmingState.High, "OSD-Off -> High failed");
            Assert(fakeOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A,
                string.Format("Expected SC2E_4B=0x7A at brightness 50, got 0x{0:X2}", fakeOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));
            Assert(fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5,
                string.Format("Expected RIU 0x042C=0xF5 (bit2=1), got 0x{0:X2}", fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));

            var sMed = engOff.SetMode(fakeOff, DimmingState.Medium, new Deadline(5000), new OpStats());
            Assert(sMed.State == DimmingState.Medium && fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5,
                "High -> Medium should remain in LD-SPI mode (0xF5)");

            var sBackOff = engOff.SetMode(fakeOff, DimmingState.Off, new Deadline(5000), new OpStats());
            Assert(sBackOff.State == DimmingState.Off, "Medium -> Off failed");
            Assert(fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1,
                string.Format("Returning to Off must restore RIU 0x042C=0xF1 (bit2=0), got 0x{0:X2}", fakeOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));

            // D. Transactional rollback restores RIU 0x042C & SC2E_4B if a subsequent SC2E write fails
            var fakeRb = new FakeMonitor(2102)
            {
                VcpBrightness = 50,
                ForceWriteFailAddress = DdcCommandPolicy.REG_FLOOR2
            };
            fakeRb.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;
            fakeRb.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF;

            var engRb = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            engRb.RollbackBudgetMs = 2000;
            bool threw = false;
            try { engRb.SetMode(fakeRb, DimmingState.High, new Deadline(300), new OpStats()); }
            catch (DdcTimeoutException) { threw = true; }
            Assert(threw, "Expected DdcTimeoutException after clean rollback");
            Assert(fakeRb.GetExactHardwareState() == DimmingState.Off, "SC2E rollback did not restore Off");
            Assert(fakeRb.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1,
                string.Format("Rollback did not restore RIU 0x042C=0xF1, got 0x{0:X2}", fakeRb.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));
            Assert(fakeRb.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0xFF,
                string.Format("Rollback did not restore SC2E_4B=0xFF, got 0x{0:X2}", fakeRb.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));

            // E. OSD-On monitor (0x042C = 0xF5 bit2=1 already): Off <-> High must NOT touch 0x042C or SC2E_4B
            var fakeOn = new FakeMonitor(2103) { VcpBrightness = 100 };
            fakeOn.SetModeRegistersDirectly(DimmingState.High);
            fakeOn.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF5;
            fakeOn.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0x7A;

            var engOn = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            engOn.SetMode(fakeOn, DimmingState.Off, new Deadline(3000), new OpStats());
            Assert(fakeOn.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5 && fakeOn.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A,
                "OSD-On -> Off must NOT alter RIU 0x042C or SC2E_4B");
            engOn.SetMode(fakeOn, DimmingState.High, new Deadline(3000), new OpStats());
            Assert(fakeOn.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5 && fakeOn.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A,
                "OSD-On -> High must NOT alter RIU 0x042C or SC2E_4B");
        }

        // =====================================================================
        // Test 22: Glitch-Free Staged Transition Invariant (Zero Dark-Flash States)
        // =====================================================================
        private static void TestGlitchFreeStagedTransitions()
        {
            var fake = new FakeMonitor(2201)
            {
                WriteDropRate = 0.30,
                StaleMode = FakeStaleMode.ReplayLastReply
            };
            int checkedWrites = 0;
            fake.OnRegWritten = delegate(uint addr, byte val)
            {
                checkedWrites++;
                byte r4a = fake.Regs[DdcCommandPolicy.REG_STRENGTH];
                byte r8c = fake.Regs[DdcCommandPolicy.REG_ENABLE];
                byte r78 = fake.Regs[DdcCommandPolicy.REG_GAIN_LO];
                byte r3e = fake.Regs[DdcCommandPolicy.REG_PARAM2];
                byte r87 = fake.Regs[DdcCommandPolicy.REG_FLOOR1];
                byte r49 = fake.Regs[DdcCommandPolicy.REG_FLOOR2];

                bool enabled = (r8c & 0x40) != 0;
                bool floorZero = (r87 == 0x00 || r49 == 0x00);
                int gain = (r78 >> 4) & 0x0F;
                int p2 = r3e & 0x0F;

                // Invariant 1: Whenever LD is enabled, Gain & Param2 MUST already be non-zero
                if (enabled)
                {
                    Assert(gain >= 8 && p2 >= 1,
                        string.Format("DARK-FLASH VIOLATION: Enable=ON while Gain={0} Param2={1} after writing 0x{2:X8}=0x{3:X2}",
                            gain, p2, addr, val));
                }

                // Invariant 2: Whenever either Floor register is 0x00 (black floor),
                // Strength=FF, Enable=ON, Gain>=8, and Param2>=1 MUST already be active!
                if (floorZero)
                {
                    Assert(r4a == 0xFF && enabled && gain >= 8 && p2 >= 1,
                        string.Format("DARK-FLASH VIOLATION: Floor=0x00 while 4A={0:X2} 8C={1:X2} 78={2:X2} 3E={3:X2} after writing 0x{4:X8}=0x{5:X2}",
                            r4a, r8c, r78, r3e, addr, val));
                }
            };

            var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            var rng = new Random(2202);
            DimmingState[] modes = new DimmingState[] { DimmingState.Off, DimmingState.Low, DimmingState.Medium, DimmingState.High };

            for (int i = 0; i < 1000; i++)
            {
                DimmingState target = modes[rng.Next(modes.Length)];
                var snap = eng.SetMode(fake, target, new Deadline(10000), new OpStats());
                Assert(snap.State == target && fake.GetExactHardwareState() == target,
                    "Staged transition mismatch at iter " + i);
            }

            Assert(checkedWrites > 2500, "Expected >2500 verified hardware writes, got " + checkedWrites);

            // Part B: Same dark-flash + bright-flash invariant starting from OSD-Off (0x042C=0xF1, SC2E_4B=0xFF, Brightness=50)
            var fakeOsdOff = new FakeMonitor(2203)
            {
                VcpBrightness = 50,
                WriteDropRate = 0.30,
                StaleMode = FakeStaleMode.ReplayLastReply
            };
            fakeOsdOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;
            fakeOsdOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF;
            fakeOsdOff.OnRegWritten = delegate(uint addr, byte val)
            {
                // Bright-flash invariant: bit 2 of RIU 0x042C MUST NEVER be 1 while SC2E_4B is still stale 0xFF!
                if ((fakeOsdOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04) != 0)
                {
                    Assert(fakeOsdOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A,
                        string.Format("BRIGHT-FLASH VIOLATION: 0x042C bit2=1 while SC2E_4B=0x{0:X2} (expected 0x7A)",
                            fakeOsdOff.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));
                }
                bool enabled = (fakeOsdOff.Regs[DdcCommandPolicy.REG_ENABLE] & 0x40) != 0;
                bool floorZero = (fakeOsdOff.Regs[DdcCommandPolicy.REG_FLOOR1] == 0x00 || fakeOsdOff.Regs[DdcCommandPolicy.REG_FLOOR2] == 0x00);
                int gain = (fakeOsdOff.Regs[DdcCommandPolicy.REG_GAIN_LO] >> 4) & 0x0F;
                if (enabled)
                {
                    Assert(gain >= 8, "OSD-Off DARK-FLASH VIOLATION: Enable=ON while Gain=" + gain);
                    Assert((fakeOsdOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04) != 0,
                        "OSD-Off BRIGHT-FLASH VIOLATION: Enable=ON while 0x042C bit2=0!");
                }
                if (floorZero) Assert(enabled && gain >= 8 && (fakeOsdOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04) != 0,
                    "OSD-Off DARK-FLASH VIOLATION: Floor=0x00 before LD+GPIO active");
            };

            var engOff = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep);
            for (int i = 0; i < 40; i++)
            {
                DimmingState target = (i % 2 == 0) ? DimmingState.High : DimmingState.Off;
                var snap = engOff.SetMode(fakeOsdOff, target, new Deadline(10000), new OpStats());
                Assert(snap.State == target, "OSD-Off staged transition failed at iter " + i);
            }
            Assert(fakeOsdOff.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1, "Final Off must restore 0x042C=0xF1");
        }

        // =====================================================================
        // Test 23: Intel IGCL ABI Struct Layouts, Connector Mapping & Read-Mode Latching
        // =====================================================================
        private static void TestIntelIgclAbiAndReadSelector()
        {
            // A. Exact MSVC x64 struct sizes & field offsets matching official Intel igcl_api.h
            Assert(Marshal.SizeOf(typeof(IntelIgclSession.ctl_application_id_t)) == 16,
                "ctl_application_id_t size must be 16");
            Assert(Marshal.SizeOf(typeof(IntelIgclSession.ctl_init_args_t)) == 36,
                "ctl_init_args_t size must be 36, got " + Marshal.SizeOf(typeof(IntelIgclSession.ctl_init_args_t)));
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_init_args_t), "ApplicationUID").ToInt32() == 20,
                "ctl_init_args_t.ApplicationUID offset must be 20");

            Assert(Marshal.SizeOf(typeof(IntelIgclSession.ctl_display_timing_t)) == 64,
                "ctl_display_timing_t size must be 64, got " + Marshal.SizeOf(typeof(IntelIgclSession.ctl_display_timing_t)));
            Assert(Marshal.SizeOf(typeof(IntelIgclSession.ctl_display_properties_t)) == 200,
                "ctl_display_properties_t size must be 200, got " + Marshal.SizeOf(typeof(IntelIgclSession.ctl_display_properties_t)));
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_display_properties_t), "Type").ToInt32() == 24,
                "ctl_display_properties_t.Type offset must be 24");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_display_properties_t), "ProtocolConverterOutput").ToInt32() == 32,
                "ctl_display_properties_t.ProtocolConverterOutput offset must be 32");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_display_properties_t), "DisplayConfigFlags").ToInt32() == 48,
                "ctl_display_properties_t.DisplayConfigFlags offset must be 48");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_display_properties_t), "Display_Timing_Info").ToInt32() == 72,
                "ctl_display_properties_t.Display_Timing_Info offset must be 72");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_display_properties_t), "ReservedFields").ToInt32() == 136,
                "ctl_display_properties_t.ReservedFields offset must be 136");

            Assert(Marshal.SizeOf(typeof(IntelIgclSession.ctl_i2c_access_args_t)) == 168,
                "ctl_i2c_access_args_t size must be 168, got " + Marshal.SizeOf(typeof(IntelIgclSession.ctl_i2c_access_args_t)));
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "Address").ToInt32() == 12,
                "ctl_i2c_access_args_t.Address offset must be 12");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "OpType").ToInt32() == 16,
                "ctl_i2c_access_args_t.OpType offset must be 16");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "Offset").ToInt32() == 20,
                "ctl_i2c_access_args_t.Offset offset must be 20");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "Flags").ToInt32() == 24,
                "ctl_i2c_access_args_t.Flags offset must be 24");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "RAD").ToInt32() == 32,
                "ctl_i2c_access_args_t.RAD offset must be 32");
            Assert(Marshal.OffsetOf(typeof(IntelIgclSession.ctl_i2c_access_args_t), "Data").ToInt32() == 40,
                "ctl_i2c_access_args_t.Data offset must be 40");

            // B. Connector mapping (native DP/HDMI + DP-to-HDMI protocol converter / dongle)
            Assert(IntelIgclSession.FormatConnector(IntelIgclSession.CTL_DISPLAY_OUTPUT_TYPES_DISPLAYPORT, 0, 0x03) == "DisplayPort",
                "Native DP connector mismatch");
            Assert(IntelIgclSession.FormatConnector(IntelIgclSession.CTL_DISPLAY_OUTPUT_TYPES_HDMI, 0, 0x03) == "HDMI",
                "Native HDMI connector mismatch");
            Assert(IntelIgclSession.FormatConnector(
                    IntelIgclSession.CTL_DISPLAY_OUTPUT_TYPES_DISPLAYPORT,
                    IntelIgclSession.CTL_DISPLAY_OUTPUT_TYPES_HDMI,
                    IntelIgclSession.CTL_DISPLAY_CONFIG_FLAG_DISPLAY_ATTACHED | IntelIgclSession.CTL_DISPLAY_CONFIG_FLAG_IS_DONGLE_CONNECTED_TO_ENCODER) == "HDMI",
                "DP-to-HDMI protocol converter should report HDMI");

            // C. IgclReadModeSelector: never latches on garbage, latches on checksum-valid reply
            var sel = new IgclReadModeSelector();
            byte[] validVcp = new byte[] { 0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0xA4 };
            byte[] badChk = new byte[] { 0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0x00 };
            byte[] buf = new byte[11];

            bool okGarbage = sel.ReadWithProbe(buf, delegate(byte addr, uint off, byte[] dest)
            {
                Array.Copy(badChk, 0, dest, 0, 11);
                return true;
            });
            Assert(okGarbage && !sel.IsLatched, "IGCL selector must NEVER latch on bad-checksum garbage");

            // Return valid VCP only on (0x6E, 0x51) -> must latch (0x6E, 0x51)
            bool okLatch = sel.ReadWithProbe(buf, delegate(byte addr, uint off, byte[] dest)
            {
                if (addr == 0x6E && off == 0x51u)
                {
                    Array.Copy(validVcp, 0, dest, 0, 11);
                    return true;
                }
                Array.Copy(badChk, 0, dest, 0, 11);
                return true;
            });
            Assert(okLatch && sel.IsLatched && sel.LatchedAddress == 0x6E && sel.LatchedOffset == 0x51u,
                "Expected IGCL selector to latch (0x6E, 0x51)");

            // Subsequent reads must issue ONLY 1 call using latched (0x6E, 0x51)
            int totalCalls = 0, matchedCalls = 0;
            sel.ReadWithProbe(buf, delegate(byte addr, uint off, byte[] dest)
            {
                totalCalls++;
                if (addr == 0x6E && off == 0x51u) matchedCalls++;
                Array.Copy(validVcp, 0, dest, 0, 11);
                return true;
            });
            Assert(totalCalls == 1 && matchedCalls == 1, "Latched IGCL selector must call only the latched mode");
        }

        // =====================================================================
        // Test 24: Cross-Process CLI OSD-Off PWM Handoff Persistence & Brightness Re-Sync
        // =====================================================================
        private static void TestCrossProcessCliPwmHandoffPersistence()
        {
            string tmpFlag = Path.Combine(Path.GetTempPath(), "XiaomiPwmHandoff_" + Guid.NewGuid().ToString("N") + ".flag");
            try
            {
                var fake = new FakeMonitor(2401) { VcpBrightness = 50 };
                fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;    // OSD-Off (Global-PWM, bit2=0)
                fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF; // Stale 100%

                // Simulated CLI Process #1: `low` enters LD-SPI at 50% (0x7A) and persists pwm_handoff.flag
                var cli1 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag);
                var sLow = cli1.SetMode(fake, DimmingState.Low, new Deadline(3000), new OpStats());
                Assert(sLow.State == DimmingState.Low, "CLI #1 low failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5, "CLI #1 must set 0x042C=0xF5");
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A, "CLI #1 must sync SC2E_4B=0x7A for 50%");
                Assert(File.Exists(tmpFlag), "CLI #1 must persist pwm_handoff.flag");

                // Simulated CLI Process #2: user changed OSD brightness to 100%, runs `high` -> SC2E_4B re-syncs to 0xFF!
                fake.VcpBrightness = 100;
                var cli2 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag);
                var sHigh = cli2.SetMode(fake, DimmingState.High, new Deadline(3000), new OpStats());
                Assert(sHigh.State == DimmingState.High, "CLI #2 high failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0xFF,
                    string.Format("CLI #2 should re-sync SC2E_4B=0xFF for 100%, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));

                // Simulated CLI Process #3: `off` MUST read persisted flag and restore RIU 0x042C=0xF1 (Global-PWM)!
                var cli3 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag);
                var sOff = cli3.SetMode(fake, DimmingState.Off, new Deadline(3000), new OpStats());
                Assert(sOff.State == DimmingState.Off, "CLI #3 off failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1,
                    string.Format("CLI #3 off MUST restore RIU 0x042C=0xF1 (Global-PWM), got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));
                Assert(!File.Exists(tmpFlag), "CLI #3 off must clear pwm_handoff.flag");
            }
            finally
            {
                try { if (File.Exists(tmpFlag)) File.Delete(tmpFlag); } catch { }
            }
        }

        // =====================================================================
        // Test 25: Boot-Scoped pwm_handoff.flag Expiry, Drift Tolerance & Intel Admin ShortReason
        // =====================================================================
        private static void TestBootScopedPwmHandoffAndIntelAdminReason()
        {
            string tmpFlag = Path.Combine(Path.GetTempPath(), "XiaomiPwmBoot_" + Guid.NewGuid().ToString("N") + ".flag");
            try
            {
                long boot1 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc).Ticks;
                long boot1WithNtpDrift = boot1 + (8L * TimeSpan.TicksPerSecond); // within +/-15s tolerance
                long boot2AfterReboot  = boot1 + (3600L * TimeSpan.TicksPerSecond); // new Windows boot session

                // A. Write flag during boot1, verify +/-15s drift still matches same boot
                var fake = new FakeMonitor(2501) { VcpBrightness = 50 };
                fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;
                fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF;

                var engBoot1 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, () => boot1);
                engBoot1.SetMode(fake, DimmingState.High, new Deadline(3000), new OpStats());
                Assert(File.Exists(tmpFlag), "Flag must be written in boot1");
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5 && fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x7A,
                    "Boot1 should enter LD-SPI at 0x7A");

                // Simulate monitor now in OSD-On (0x042C=0xF5, SC2E_4B=0xCC) AFTER a reboot (boot2):
                // Stale flag from boot1 MUST be ignored & deleted — must NOT overwrite SC2E_4B or clear 0x042C bit 2!
                fake.VcpBrightness = 100;
                fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF5;
                fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xCC;

                var engBoot2 = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, () => boot2AfterReboot);
                Assert(!File.Exists(tmpFlag), "Stale previous-boot pwm_handoff.flag MUST be deleted on load");

                engBoot2.SetMode(fake, DimmingState.Medium, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0xCC,
                    string.Format("Previous-boot flag MUST NOT overwrite SC2E_4B, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));

                engBoot2.SetMode(fake, DimmingState.Off, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5,
                    string.Format("Previous-boot flag MUST NOT clear RIU 0x042C bit 2 on Off, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));

                // B. Corrupt flag file MUST also be ignored and deleted
                File.WriteAllText(tmpFlag, "not-a-timestamp");
                var engCorrupt = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, () => boot1);
                Assert(!File.Exists(tmpFlag), "Corrupt pwm_handoff.flag MUST be deleted");
                engCorrupt.SetMode(fake, DimmingState.Off, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5, "Corrupt flag must not alter 0x042C");

                // C. Same boot within +/-15s NTP drift MUST still restore 0x042C=0xF1 on Off
                File.WriteAllText(tmpFlag, boot1.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var engDrift = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, () => boot1WithNtpDrift);
                engDrift.SetMode(fake, DimmingState.Off, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1 && !File.Exists(tmpFlag),
                    "Same-boot flag within +/-15s drift must restore 0x042C=0xF1 and clear flag");

                // D. Intel IGCL non-Admin DdcProtocolException produces explicit ShortReason for tray UI
                var adminRes = OperationResult.FromException(
                    new DdcProtocolException("ctlI2CAccess denied", "Run as Admin (Intel IGCL)"),
                    "Intel", "HDMI", null, new OpStats());
                Assert(!adminRes.Success && adminRes.ErrorKind == OperationErrorKind.ProtocolError &&
                       adminRes.ShortReason == "Run as Admin (Intel IGCL)",
                    "Expected ShortReason='Run as Admin (Intel IGCL)', got '" + adminRes.ShortReason + "'");
            }
            finally
            {
                try { if (File.Exists(tmpFlag)) File.Delete(tmpFlag); } catch { }
            }
        }

        // =====================================================================
        // Test 26: Intel Elevated Startup Scheduled Task XML Generation & Round-Trip
        // =====================================================================
        private static void TestStartupTaskXmlGeneration()
        {
            string user = @"MY-PC\Alex & Co";
            string exe  = @"C:\Tools\R&D\XiaomiDimming.exe";
            string xml  = StartupTaskHelper.BuildTaskXml(user, exe);

            Assert(xml.IndexOf("<LogonTrigger>", StringComparison.Ordinal) >= 0, "Missing LogonTrigger");
            Assert(xml.IndexOf("<RunLevel>HighestAvailable</RunLevel>", StringComparison.Ordinal) >= 0, "Missing HighestAvailable RunLevel");
            Assert(xml.IndexOf("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", StringComparison.Ordinal) >= 0, "Missing DisallowStartIfOnBatteries=false");
            Assert(xml.IndexOf("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", StringComparison.Ordinal) >= 0, "Missing StopIfGoingOnBatteries=false");
            Assert(xml.IndexOf("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.Ordinal) >= 0, "Missing ExecutionTimeLimit=PT0S");
            Assert(xml.IndexOf("<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>", StringComparison.Ordinal) >= 0, "Missing MultipleInstancesPolicy=IgnoreNew");
            Assert(xml.IndexOf(@"MY-PC\Alex &amp; Co", StringComparison.Ordinal) >= 0, "UserId must be XML-escaped");
            Assert(xml.IndexOf(@"<Command>C:\Tools\R&amp;D\XiaomiDimming.exe</Command>", StringComparison.Ordinal) >= 0, "Command path must be XML-escaped");

            string extracted = StartupTaskHelper.ExtractCommandFromTaskXml(xml);
            Assert(extracted == exe, "ExtractCommandFromTaskXml round-trip mismatch: " + extracted);

            // Paths with spaces must be quoted in <Command> and round-trip cleanly after trimming quotes
            string spacedExe = @"C:\Program Files\Xiaomi & Redmi\XiaomiDimming.exe";
            string spacedXml = StartupTaskHelper.BuildTaskXml(user, spacedExe);
            Assert(spacedXml.IndexOf("<Command>&quot;C:\\Program Files\\Xiaomi &amp; Redmi\\XiaomiDimming.exe&quot;</Command>", StringComparison.Ordinal) >= 0,
                "Command path with spaces must be XML-quoted");
            string spacedExtracted = StartupTaskHelper.ExtractCommandFromTaskXml(spacedXml).Trim('"');
            Assert(spacedExtracted == spacedExe, "Spaced path round-trip mismatch: " + spacedExtracted);

            // Stage 1 security guardrails: elevated tasks MUST only accept locked %ProgramFiles% .exe paths
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            Assert(StartupTaskHelper.IsSecureElevatedExecutablePath(Path.Combine(pf, @"XiaomiDimming\XiaomiDimming.exe")),
                "Program Files path must be accepted for elevated task");
            Assert(!StartupTaskHelper.IsSecureElevatedExecutablePath(@"C:\Users\Alex\Downloads\XiaomiDimming.exe"),
                "User Downloads path must be rejected for elevated task");
            Assert(!StartupTaskHelper.IsSecureElevatedExecutablePath(pf + @"Evil\XiaomiDimming.exe"),
                "Prefix-spoofed Program FilesEvil path must be rejected");
            Assert(!StartupTaskHelper.IsSecureElevatedExecutablePath(Path.Combine(pf, @"XiaomiDimming\..\..\Users\Alex\XiaomiDimming.exe")),
                "Traversal outside Program Files must be rejected");
            Assert(!StartupTaskHelper.IsSecureElevatedExecutablePath(Path.Combine(pf, @"XiaomiDimming\script.bat")),
                "Non-.exe path must be rejected");
            Assert(!StartupTaskHelper.CreateOrUpdateTask(user, @"C:\Users\Alex\Downloads\XiaomiDimming.exe"),
                "CreateOrUpdateTask must refuse user-writable executable path");

            // Cross-privilege current-user mutex factory round-trip (Local\ namespace compatibility)
            bool mtxCreated;
            string testMtxName = @"Local\XiaomiGPro27iSelfTestMutex_" + Guid.NewGuid().ToString("N");
            using (var m1 = DdcMutexFactory.OpenOrCreateCurrentUserMutex(testMtxName, false, out mtxCreated))
            {
                Assert(m1 != null && mtxCreated, "Expected fresh current-user mutex creation");
                Assert(m1.WaitOne(1000), "Must acquire fresh current-user mutex");
                try
                {
                    bool mtxCreated2;
                    using (var m2 = DdcMutexFactory.OpenOrCreateCurrentUserMutex(testMtxName, false, out mtxCreated2))
                    {
                        Assert(m2 != null && !mtxCreated2, "Expected opening existing current-user mutex");
                    }
                }
                finally { m1.ReleaseMutex(); }
            }
        }

        // =====================================================================
        // Test 27: Windows HDR Detector Win32 ABI Layouts & Separate SDR/HDR Enforce Memory
        // =====================================================================
        private static void TestHdrDetectorAbiAndSeparateEnforceMemory()
        {
            // A. Exact Win32 x64 DisplayConfig struct sizes (wingdi.h)
            Assert(Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_PATH_INFO)) == 72,
                "DISPLAYCONFIG_PATH_INFO size must be 72, got " + Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_PATH_INFO)));
            Assert(Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_MODE_INFO)) == 64,
                "DISPLAYCONFIG_MODE_INFO size must be 64, got " + Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_MODE_INFO)));
            Assert(Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_TARGET_DEVICE_NAME)) == 420,
                "DISPLAYCONFIG_TARGET_DEVICE_NAME size must be 420, got " + Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_TARGET_DEVICE_NAME)));
            Assert(Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO)) == 32,
                "DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO size must be 32, got " + Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO)));
            Assert(Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2)) == 36,
                "DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 size must be 36, got " + Marshal.SizeOf(typeof(WindowsHdrDetector.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2)));

            // B. Supported monitor EDID matching (XMI27B2 & XMIB015)
            Assert(WindowsHdrDetector.IsSupportedMonitorEdid(0xA961, 0x27B2), "Must match XMI27B2 (LE)");
            Assert(WindowsHdrDetector.IsSupportedMonitorEdid(0x61A9, 0x27B2), "Must match XMI27B2 (BE)");
            Assert(WindowsHdrDetector.IsSupportedMonitorEdid(0xA961, 0xB015), "Must match XMIB015");
            Assert(!WindowsHdrDetector.IsSupportedMonitorEdid(0x1E6D, 0x5B7F), "Must reject unrelated monitor");

            // C. Separate SDR & HDR Enforce memory persistence + legacy desired_mode migration
            string tmpCfg = Path.Combine(Path.GetTempPath(), "XiaomiSdrHdrCfg_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                // Legacy v1.2 config (only desired_mode=off) migrates to SDR=Off, HDR=Unknown
                File.WriteAllLines(tmpCfg, new string[] { "enforce=true", "desired_mode=off" });
                var migrated = AppSettings.LoadFrom(tmpCfg);
                Assert(migrated.EnforceMode, "EnforceMode should load true");
                Assert(migrated.DesiredModeSdr == DimmingState.Off, "Legacy desired_mode must migrate to DesiredModeSdr=Off");
                Assert(migrated.DesiredModeHdr == DimmingState.Unknown, "Legacy config must leave DesiredModeHdr=Unknown");

                // Setting HDR mode must NOT overwrite SDR mode
                migrated.SetDesiredMode(true, DimmingState.High);
                migrated.SaveTo(tmpCfg);

                var reloaded = AppSettings.LoadFrom(tmpCfg);
                Assert(reloaded.GetDesiredMode(false) == DimmingState.Off, "SDR slot must stay Off");
                Assert(reloaded.GetDesiredMode(true) == DimmingState.High, "HDR slot must persist High");
            }
            finally
            {
                try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
            }
        }

        // =====================================================================
        // Test 28: Win11 ACM vs HDR Classification & OSD-Off HDR<->SDR Backlight Recovery
        // =====================================================================
        private static void TestWin11AcmAndHdrSdrOsdOffRecovery()
        {
            // A. Win11 24H2+ GET_ADVANCED_COLOR_INFO_2 classification: ACM (WCG=1) MUST NEVER be treated as HDR!
            bool isAcm;
            Assert(!WindowsHdrDetector.ClassifyColorInfo2IsHdr(WindowsHdrDetector.DISPLAYCONFIG_ADVANCED_COLOR_MODE_SDR, out isAcm) && !isAcm,
                "ColorInfo2 SDR(0) must be SDR, not ACM/HDR");
            Assert(!WindowsHdrDetector.ClassifyColorInfo2IsHdr(WindowsHdrDetector.DISPLAYCONFIG_ADVANCED_COLOR_MODE_WCG, out isAcm) && isAcm,
                "ColorInfo2 WCG/ACM(1) must be SDR (ACM), NEVER HDR");
            Assert(WindowsHdrDetector.ClassifyColorInfo2IsHdr(WindowsHdrDetector.DISPLAYCONFIG_ADVANCED_COLOR_MODE_HDR, out isAcm) && !isAcm,
                "ColorInfo2 HDR(2) must be HDR");

            // B. Legacy Win10/pre-24H2 fallback: advancedColorEnabled + wideColorEnforced (0x06) must be SDR (ACM), not HDR
            Assert(!WindowsHdrDetector.ClassifyLegacyColorInfoIsHdr(0x00u, out isAcm) && !isAcm, "Legacy 0x00 must be SDR");
            Assert(!WindowsHdrDetector.ClassifyLegacyColorInfoIsHdr(0x06u, out isAcm) && isAcm, "Legacy 0x06 (ACM) must be SDR (ACM), NEVER HDR");
            Assert(WindowsHdrDetector.ClassifyLegacyColorInfoIsHdr(0x02u, out isAcm) && !isAcm, "Legacy 0x02 must be HDR");

            // C. OSD-Off -> HDR (Enforce High @ 100%) -> SDR (firmware resets SC2E=Off, leaves 0x042C=0xF5 & SC2E_4B=0xFF stuck!)
            string tmpFlag = Path.Combine(Path.GetTempPath(), "XiaomiHdrSdrRecovery_" + Guid.NewGuid().ToString("N") + ".flag");
            try
            {
                // C. OSD-Off (SDR brightness=20%) -> HDR (VCP 0x10 STILL reports 20% on Xiaomi firmware!) ->
                //    SetMode(High) MUST write SC2E_4B=0xFF (100% HDR), NEVER 0x2E (20%)!
                bool simulatedHdr = true;
                var fake = new FakeMonitor(2801) { VcpBrightness = 20 }; // Real hardware: VCP 0x10 still reports SDR 20% in HDR!
                fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1;     // OSD-Off (Global-PWM, bit2=0)
                fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0x2E;  // Stale 20% from earlier SDR

                var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, null, () => simulatedHdr);
                var sHdrHigh = eng.SetMode(fake, DimmingState.High, new Deadline(3000), new OpStats());
                Assert(sHdrHigh.State == DimmingState.High, "HDR SetMode(High) failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF5, "HDR High from OSD-Off must set 0x042C=0xF5");
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0xFF,
                    string.Format("HDR High with SDR VCP=20%% MUST set SC2E_4B=0xFF (100%% HDR), got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));
                Assert(DimmingEngine.IsPwmHandoffFileActive(tmpFlag, null), "pwm_handoff.flag must be active");

                // Simulate HDR -> SDR transition: firmware resets SC2E to Off,
                // BUT leaves RIU 0x042C=0xF5 (bit2=1) and SC2E_4B=0xFF (100% blinding brightness) stuck!
                simulatedHdr = false;
                fake.VcpBrightness = 20;
                fake.Regs[DdcCommandPolicy.REG_STRENGTH] = 0x00;
                fake.Regs[DdcCommandPolicy.REG_ENABLE]   = 0x00;
                fake.Regs[DdcCommandPolicy.REG_GAIN_LO]  = 0x03;
                fake.Regs[DdcCommandPolicy.REG_PARAM2]   = 0x80;
                fake.Regs[DdcCommandPolicy.REG_FLOOR1]   = 0xF5;
                fake.Regs[DdcCommandPolicy.REG_FLOOR2]   = 0xF5;
                // (fake.Regs[REG_BL_MODE_GPIO] remains 0xF5, fake.Regs[REG_GLOBAL_STRENGTH] remains 0xFF)

                // Session invalidated on DisplaySettingsChanged (flag MUST remain alive!)
                eng.InvalidateGate();
                Assert(DimmingEngine.IsPwmHandoffFileActive(tmpFlag, null), "pwm_handoff.flag must survive DisplaySettingsChanged");

                // WarmStatus MUST report State=Off WITH HasBacklightInfo=true & BlModeGpio=0xF5 (bit2=1 stuck!)
                var warm = eng.WarmStatus(fake, new Deadline(3000), new OpStats());
                Assert(warm.State == DimmingState.Off && warm.HasBacklightInfo && (warm.BlModeGpio & 0x04) != 0,
                    "WarmStatus must expose stuck RIU 0x042C bit 2 = 1 after HDR -> SDR");

                // One-shot SetMode(Off) restores RIU 0x042C=0xF1 (Global-PWM @ OSD 20%) and clears pwm_handoff.flag!
                var sSdrOff = eng.SetMode(fake, DimmingState.Off, new Deadline(3000), new OpStats());
                Assert(sSdrOff.State == DimmingState.Off, "SDR recovery SetMode(Off) failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] == 0xF1,
                    string.Format("SDR recovery MUST restore RIU 0x042C=0xF1, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO]));
                Assert(!DimmingEngine.IsPwmHandoffFileActive(tmpFlag, null), "pwm_handoff.flag must be cleared after restoring Global-PWM");

                // D. Reverse direction: OSD-Off -> SDR High @ 20% (SC2E_4B=0x2E) -> HDR (VCP still 20%!) -> SetMode(High) MUST re-sync SC2E_4B=0xFF!
                simulatedHdr = false;
                fake.VcpBrightness = 20;
                eng.SetMode(fake, DimmingState.High, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x2E, "SDR High @ 20% must set SC2E_4B=0x2E");

                simulatedHdr = true; // Entered HDR while VCP 0x10 still reports 20%!
                eng.InvalidateGate();
                eng.SetMode(fake, DimmingState.High, new Deadline(3000), new OpStats());
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0xFF,
                    string.Format("HDR High after SDR 20%% (with VCP still 20%%) must re-sync SC2E_4B=0xFF, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));

                // E. Floor-raising transition (High -> Low) in SDR MUST re-sync SC2E_4B from 0xFF down to 0x2E (20%)!
                simulatedHdr = false;
                fake.VcpBrightness = 20;
                eng.InvalidateGate();
                var sLow = eng.SetMode(fake, DimmingState.Low, new Deadline(3000), new OpStats());
                Assert(sLow.State == DimmingState.Low, "HDR High -> SDR Low failed");
                Assert(fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] == 0x2E,
                    string.Format("Floor-raising High->Low MUST re-sync SC2E_4B=0x2E for 20%%, got 0x{0:X2}", fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH]));
            }
            finally
            {
                try { if (File.Exists(tmpFlag)) File.Delete(tmpFlag); } catch { }
            }
        }

        // =====================================================================
        // Test 29: Stage 2 Rollback Safety, Atomic Config & Bounded Log Tail
        // =====================================================================
        private static void TestStage2RollbackAndStability()
        {
            // A. Controlled bit masks match DdcCommandPolicy.CheckWrite exactly (#7)
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_ENABLE) == 0x40, "SC2E_8C mask must be 0x40");
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_GAIN_LO) == 0xF0, "SC2E_78 mask must be 0xF0");
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_GAIN_HI) == 0x01, "SC2E_79 mask must be 0x01");
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_PARAM2) == 0x0F, "SC2E_3E mask must be 0x0F");
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_BL_MODE_GPIO) == 0x04, "0x042C mask must be 0x04");
            Assert(DdcCommandPolicy.GetControlledBitMask(DdcCommandPolicy.REG_GLOBAL_STRENGTH) == 0xFF, "SC2E_4B mask must be 0xFF");

            // B. Failed SC2E_4B write when already in target LD state MUST NOT silently return success (#6)
            string tmpFlag = Path.Combine(Path.GetTempPath(), "xiaomi_stage2_rb_" + Guid.NewGuid().ToString("N") + ".flag");
            try
            {
                long boot = 500000000000000000L;
                File.WriteAllText(tmpFlag, boot.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var fake = new FakeMonitor(2901);
                fake.Regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF;
                fake.Regs[DdcCommandPolicy.REG_ENABLE]   = 0x40;
                fake.Regs[DdcCommandPolicy.REG_GAIN_LO]  = 0xF3;
                fake.Regs[DdcCommandPolicy.REG_GAIN_HI]  = 0x24;
                fake.Regs[DdcCommandPolicy.REG_PARAM2]   = 0x88;
                fake.Regs[DdcCommandPolicy.REG_FLOOR1]   = 0x00;
                fake.Regs[DdcCommandPolicy.REG_FLOOR2]   = 0x00;
                fake.VcpBrightness = 100; // Target SC2E_4B = 0xFF
                fake.Regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF5;
                fake.Regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0x2E; // Needs brightness update to 0xFF
                fake.ForceWriteFailAddress = DdcCommandPolicy.REG_GLOBAL_STRENGTH; // Fail SC2E_4B write!

                var eng = new DimmingEngine(new AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VerifiedProfiles, false, NoSleep, tmpFlag, () => boot, () => true);
                eng.RollbackBudgetMs = 80;
                eng.PostRollbackMeasureBudgetMs = 80;

                bool threw = false;
                try
                {
                    eng.SetMode(fake, DimmingState.High, new Deadline(120), new OpStats());
                }
                catch (DdcTimeoutException) { threw = true; }
                catch (PartialStateException) { threw = true; }
                Assert(threw, "Failed SC2E_4B write MUST throw (never silently return success when SC2E regs already match target)");
            }
            finally
            {
                try { if (File.Exists(tmpFlag)) File.Delete(tmpFlag); } catch { }
            }

            // C. Atomic AppSettings.SaveTo round-trip leaves no leftover .tmp files (#22)
            string tmpDir = Path.Combine(Path.GetTempPath(), "xiaomi_stage2_cfg_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmpDir);
                string cfg = Path.Combine(tmpDir, "config.txt");
                var s = new AppSettings { EnforceMode = true, DesiredModeSdr = DimmingState.Off, DesiredModeHdr = DimmingState.High };
                s.SaveTo(cfg);
                s.DesiredModeSdr = DimmingState.Low;
                s.SaveTo(cfg);
                var reloaded = AppSettings.LoadFrom(cfg);
                Assert(reloaded.EnforceMode && reloaded.DesiredModeSdr == DimmingState.Low && reloaded.DesiredModeHdr == DimmingState.High,
                    "Atomic SaveTo round-trip failed");
                Assert(Directory.GetFiles(tmpDir, "*.tmp").Length == 0, "Atomic SaveTo leaked .tmp file");

                // D. DiagnosticsLog.GetLastLines reads bounded tail cleanly on >64KB file (#23)
                string bigLog = Path.Combine(tmpDir, "big.log");
                using (var sw = new StreamWriter(bigLog, false, System.Text.Encoding.UTF8))
                {
                    for (int n = 0; n < 1500; n++)
                        sw.WriteLine("LINE_" + n.ToString("D4") + "_" + new string('X', 60));
                }
                var log = new DiagnosticsLog(bigLog, 1024 * 1024);
                string[] tail = log.GetLastLines(5);
                Assert(tail.Length == 5 && tail[0].StartsWith("LINE_1495_") && tail[4].StartsWith("LINE_1499_"),
                    "Bounded GetLastLines tail mismatch");
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        // =====================================================================
        // Test 30: UpdateChecker Offline JSON, SemVer & URL Allowlist Safety
        // =====================================================================
        private static void TestUpdateCheckerOffline()
        {
            // A. Semantic version parsing & strict comparison (zero live network calls)
            Version v;
            Assert(UpdateChecker.TryParseSemanticVersion("v1.3.10", out v) && v == new Version(1, 3, 10, 0), "Parse v1.3.10");
            Assert(UpdateChecker.TryParseSemanticVersion("1.3.2", out v) && v == new Version(1, 3, 2, 0), "Parse 1.3.2");
            Assert(UpdateChecker.TryParseSemanticVersion("v1.3.2-rc1", out v) && v == new Version(1, 3, 2, 0), "Parse v1.3.2-rc1");
            Assert(UpdateChecker.TryParseSemanticVersion("V2.0", out v) && v == new Version(2, 0, 0, 0), "Parse V2.0");
            Assert(!UpdateChecker.TryParseSemanticVersion("", out v), "Reject empty version");
            Assert(!UpdateChecker.TryParseSemanticVersion("not-a-version", out v), "Reject non-numeric version");

            Version cur = new Version(1, 3, 2, 0);
            Assert(UpdateChecker.IsNewerVersion(new Version(1, 3, 10, 0), cur), "1.3.10 > 1.3.2");
            Assert(!UpdateChecker.IsNewerVersion(new Version(1, 3, 1, 0), cur), "1.3.1 must not be newer than 1.3.2");
            Assert(!UpdateChecker.IsNewerVersion(new Version(1, 3, 2, 0), cur), "1.3.2 == 1.3.2 must not be newer");

            // B. Top-level JSON extraction ignores nested/body spoofed keys
            string fakeUpdateJson =
                "{\"body\":\"fake \\\"tag_name\\\": \\\"v9.9.9\\\"\",\"author\":{\"tag_name\":\"v8.8.8\"}," +
                "\"tag_name\":\"v1.3.10\",\"html_url\":\"https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.3.10\"}";
            UpdateCheckResult newerRes = UpdateChecker.ParseLatestReleaseResponse(fakeUpdateJson, cur);
            Assert(newerRes.Success && newerRes.UpdateAvailable, "1.3.10 JSON must report update available");
            Assert(newerRes.LatestVersionText == "1.3.10" && newerRes.CurrentVersionText == "1.3.2", "Version texts mismatch");
            Assert(newerRes.ReleaseUrl == "https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.3.10", "Trusted tag URL preserved");

            string olderJson = "{\"tag_name\":\"v1.3.1\",\"html_url\":\"https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.3.1\"}";
            UpdateCheckResult olderRes = UpdateChecker.ParseLatestReleaseResponse(olderJson, cur);
            Assert(olderRes.Success && !olderRes.UpdateAvailable, "1.3.1 against 1.3.2 must report up to date");

            string sameRcJson = "{\"tag_name\":\"v1.3.2-rc1\",\"html_url\":\"https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.3.2-rc1\"}";
            UpdateCheckResult sameRcRes = UpdateChecker.ParseLatestReleaseResponse(sameRcJson, cur);
            Assert(sameRcRes.Success && !sameRcRes.UpdateAvailable, "v1.3.2-rc1 against 1.3.2 must not report newer");

            // C. Hard URL allowlist rejects non-GitHub, wrong-repo, file://, traversal, and whitespace URLs
            string evilJson = "{\"tag_name\":\"v1.4.0\",\"html_url\":\"https://evil.example/download.exe\"}";
            UpdateCheckResult evilRes = UpdateChecker.ParseLatestReleaseResponse(evilJson, cur);
            Assert(evilRes.Success && evilRes.UpdateAvailable, "Evil URL test should still parse tag");
            Assert(evilRes.ReleaseUrl == UpdateChecker.OfficialReleasesUrl, "Non-GitHub html_url MUST fall back to official releases URL");

            Assert(UpdateChecker.ResolveSafeReleaseUrl("https://github.com/other/repo/releases/tag/v9.9.9") == UpdateChecker.OfficialReleasesUrl, "Reject other repo");
            Assert(UpdateChecker.ResolveSafeReleaseUrl("file:///C:/Windows/System32/cmd.exe") == UpdateChecker.OfficialReleasesUrl, "Reject file:// URL");
            Assert(UpdateChecker.ResolveSafeReleaseUrl("https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.4.0?redir=evil") == UpdateChecker.OfficialReleasesUrl, "Reject query params");
            Assert(UpdateChecker.ResolveSafeReleaseUrl("https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/v1.4.0 bad") == UpdateChecker.OfficialReleasesUrl, "Reject whitespace");
            Assert(UpdateChecker.ResolveSafeReleaseUrl("https://github.com/abdull935/xiaomi-gpro27i-local-dimming/releases/tag/../../other") == UpdateChecker.OfficialReleasesUrl, "Reject path traversal");
        }

        private static int Main()
        {
            Console.WriteLine("=== Xiaomi G Pro 27i SelfTests (v1.3.2 — AMD + NVIDIA + Intel IGCL + ACM/HDR) ===");
            RunTest("1. Verified Wire Frame & Checksum Vectors (§1.1)", TestFrameVectors);
            RunTest("2. DdcCommandPolicy Allowlist & Write Mask Enforcement (§1.2/1.3)", TestCommandPolicy);
            RunTest("3. H1 Regression: Old Unbound Fails vs 100k Bound Reads = 0 Stale (§3.1)", TestH1Regression);
            RunTest("4. 10,000 Random SetMode/Toggle Ops @ 30% Drops in Both Stale Modes", TestFuzz10000Transitions);
            RunTest("5. Firmware Gate Negative Profiles & Unskippable Panel/SC2E Checks (§3.2)", TestFirmwareGateNegativeProfiles);
            RunTest("6. Empty Allowlist Enforces Read-Only Mode (0 Writes)", TestEmptyAllowlistReadOnly);
            RunTest("7. Shared Wall-Clock Deadline Enforcement Under Hang", TestDeadlineEnforcement);
            RunTest("8. Transactional Rollback (Clean Restore + Permanent Hang PartialState)", TestRollbackOnFailure);
            RunTest("9. DecodeState (4 Real Modes + HDR SC2E_79 Variance + Hybrids)", TestDecodeState);
            RunTest("10. DP AUX 16-Byte Chunked CC 36 Regression", TestDpAux16ByteChunkedPanelId);
            RunTest("11. OperationResult Error Kinds & Safety Abort Classification", TestOperationResultErrorKinds);
            RunTest("12. SessionManager Persistent Reuse & Gate Caching", TestSessionManagerReuseAndGateCaching);
            RunTest("13. SessionManager Invalidation (Explicit + 3 Transport Faults)", TestSessionManagerInvalidation);
            RunTest("14. Rolling DiagnosticsLog Rotation & Tail Retrieval", TestRollingDiagnosticsLog);
            RunTest("15. NVAPI Checksum-Validated Read Address Latching", TestNvapiReadAddressLatching);
            RunTest("16. CLI Exit Codes (0,2,3,4,5,6) & Probe / --json Output", TestCliExitCodesAndProbeJson);
            RunTest("17. AppSettings AltGr-Safe Defaults & Config Persistence", TestAppSettingsRoundTrip);
            RunTest("18. MT9800 180Hz VSync ISR Bank-Race Consensus Guard", TestVsyncIsrBankRaceGuard);
            RunTest("19. WarmStatus Read-Only Pre-Warming & Burst-Write Safety", TestWarmStatusAndBurstWrite);
            RunTest("20. EDID Decoder (XMI27B2 / XMIB015) & Verified Model Gate", TestEdidModelsAndXmib015ReadOnly);
            RunTest("21. OSD-Off Backlight Mode Handoff (RIU 0x042C bit 2 + SC2E_4B)", TestOsdOffBacklightModeHandoff);
            RunTest("22. Glitch-Free Staged Transition Invariant (Zero Dark-Flash States)", TestGlitchFreeStagedTransitions);
            RunTest("23. Intel IGCL ABI Struct Layouts, Connector Mapping & Read-Mode Latching", TestIntelIgclAbiAndReadSelector);
            RunTest("24. Cross-Process CLI OSD-Off PWM Handoff Persistence & Brightness Re-Sync", TestCrossProcessCliPwmHandoffPersistence);
            RunTest("25. Boot-Scoped pwm_handoff.flag Expiry, Drift Tolerance & Intel Admin ShortReason", TestBootScopedPwmHandoffAndIntelAdminReason);
            RunTest("26. Intel Elevated Startup Scheduled Task XML Generation & Round-Trip", TestStartupTaskXmlGeneration);
            RunTest("27. Windows HDR Detector Win32 ABI Layouts & Separate SDR/HDR Enforce Memory", TestHdrDetectorAbiAndSeparateEnforceMemory);
            RunTest("28. Win11 ACM vs HDR Classification & OSD-Off HDR<->SDR Backlight Recovery", TestWin11AcmAndHdrSdrOsdOffRecovery);
            RunTest("29. Stage 2 Rollback Safety, Atomic Config & Bounded Log Tail", TestStage2RollbackAndStability);
            RunTest("30. UpdateChecker Offline JSON, SemVer & URL Allowlist Safety", TestUpdateCheckerOffline);

            Console.WriteLine("------------------------------------------------------------");
            Console.WriteLine("Result: {0} passed, {1} failed", passed, failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
