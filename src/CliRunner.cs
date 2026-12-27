using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace XiaomiDimming
{
    internal static class CliRunner
    {
        public static int ExitCodeForError(OperationErrorKind kind)
        {
            switch (kind)
            {
                case OperationErrorKind.None: return 0;
                case OperationErrorKind.MonitorNotFound: return 3;
                case OperationErrorKind.FirmwareNotVerified:
                case OperationErrorKind.PolicyViolation: return 4;
                case OperationErrorKind.Timeout:
                case OperationErrorKind.ProtocolError: return 5;
                case OperationErrorKind.PartialState: return 6;
                default: return 1;
            }
        }

        public static int Run(
            string[] args,
            AppSettings settings,
            SessionManager managerOverride,
            TextWriter stdout,
            TextWriter stderr,
            Action notifyTrayOnChange)
        {
            if (args == null || args.Length == 0)
            {
                PrintUsage(stdout);
                return 2;
            }

            string command = null;
            bool json = false;
#if SELFTEST
            bool useFake = false;
            bool fakeBadFw = false;
#endif

            for (int i = 0; i < args.Length; i++)
            {
                string a = (args[i] ?? "").Trim();
                string al = a.ToLowerInvariant();
                if (al == "--json") { json = true; continue; }
                if (al == "--help" || al == "-h" || al == "/?")
                {
                    PrintUsage(stdout);
                    return 0;
                }
#if SELFTEST
                if (al == "--fake") { useFake = true; continue; }
                if (al == "--fake-bad-fw") { useFake = true; fakeBadFw = true; continue; }
#endif
                if (al.StartsWith("-"))
                {
                    stderr.WriteLine("Unknown option: " + a);
                    PrintUsage(stderr);
                    return 2;
                }
                if (command == null)
                {
                    command = al;
                }
                else
                {
                    stderr.WriteLine("Unexpected extra argument: " + a);
                    PrintUsage(stderr);
                    return 2;
                }
            }

            if (string.IsNullOrEmpty(command))
            {
                PrintUsage(stderr);
                return 2;
            }

            if (command != "status" && command != "high" && command != "on" &&
                command != "medium" && command != "med" && command != "low" &&
                command != "off" && command != "toggle" && command != "probe")
            {
                stderr.WriteLine("Unknown command: " + command);
                PrintUsage(stderr);
                return 2;
            }

            SessionManager localFakeManager = null;
            try
            {
                SessionManager mgr = managerOverride;
#if SELFTEST
                if (mgr == null && useFake)
                {
                    var fake = new FakeMonitor(1337);
                    if (fakeBadFw) fake.VcpFD = 0x9999;
                    localFakeManager = new SessionManager(
                        delegate() { return fake; },
                        allow => new DimmingEngine(
                            new AdaptiveProbeOrPrimeBufferPrimer(),
                            KnownFirmware.VerifiedProfiles,
                            allow,
                            delegate(int ms) { }),
                        false,
                        null);
                    localFakeManager.SetAllowUnknownFirmware(settings != null && settings.AllowUnknownFirmware);
                    mgr = localFakeManager;
                }
#endif
                if (mgr == null && settings != null)
                {
                    XiaomiMonitorController.SetAllowUnknownFirmware(settings.AllowUnknownFirmware);
                }

                DimmingState toggleTarget = settings != null ? settings.ToggleTarget : DimmingState.High;
                OperationResult res;
                bool isWriteCmd = false;

                if (command == "probe")
                {
                    res = mgr != null ? mgr.ProbeReadOnly() : XiaomiMonitorController.ProbeResult();
                }
                else if (command == "status")
                {
                    res = mgr != null ? mgr.GetStatus() : XiaomiMonitorController.GetStatusResult();
                }
                else if (command == "toggle")
                {
                    isWriteCmd = true;
                    res = mgr != null ? mgr.Toggle(toggleTarget) : XiaomiMonitorController.ToggleResult(toggleTarget);
                }
                else if (command == "high" || command == "on")
                {
                    isWriteCmd = true;
                    res = mgr != null ? mgr.SetMode(DimmingState.High) : XiaomiMonitorController.SetModeResult(DimmingState.High);
                }
                else if (command == "medium" || command == "med")
                {
                    isWriteCmd = true;
                    res = mgr != null ? mgr.SetMode(DimmingState.Medium) : XiaomiMonitorController.SetModeResult(DimmingState.Medium);
                }
                else if (command == "low")
                {
                    isWriteCmd = true;
                    res = mgr != null ? mgr.SetMode(DimmingState.Low) : XiaomiMonitorController.SetModeResult(DimmingState.Low);
                }
                else
                {
                    isWriteCmd = true;
                    res = mgr != null ? mgr.SetMode(DimmingState.Off) : XiaomiMonitorController.SetModeResult(DimmingState.Off);
                }

                if (json)
                {
                    WriteJsonOutput(stdout, command, res);
                }
                else if (command == "probe")
                {
                    WriteProbeText(stdout, stderr, res);
                }
                else if (res.Success)
                {
                    stdout.WriteLine(string.Format("Xiaomi G Pro 27i ({0} / {1}): Local Dimming = {2} [{3}] ({4} ms)",
                        res.Connector, res.GpuVendor, res.State.ToString().ToUpperInvariant(),
                        res.Snapshot.FormatRegisters(), res.Stats.ElapsedMs));
                }
                else
                {
                    stderr.WriteLine("Error [" + res.ErrorKind + "]: " + res.Message);
                    if (res.Snapshot != null)
                        stderr.WriteLine("Measured registers: [" + res.Snapshot.FormatRegisters() + "]");
                }

                if (res.Success && isWriteCmd)
                {
                    // Keep Enforce Mode's saved SDR/HDR target synced with real CLI writes (#33).
                    if (mgr == null && settings != null && res.State != DimmingState.Unknown)
                    {
                        try
                        {
                            bool isHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
                            settings.SetDesiredMode(isHdr, res.State);
                            settings.Save();
                        }
                        catch { }
                    }
                    if (notifyTrayOnChange != null)
                        notifyTrayOnChange();
                }

                return res.Success ? 0 : ExitCodeForError(res.ErrorKind);
            }
            finally
            {
                if (localFakeManager != null) localFakeManager.Dispose();
            }
        }

        private static void PrintUsage(TextWriter w)
        {
            w.WriteLine("Xiaomi G Pro 27i Local Dimming Controller (AMD ADL + NVIDIA NVAPI + Intel IGCL)");
            w.WriteLine("Supported GPUs: AMD (ADL), NVIDIA (NVAPI), and Intel (IGCL: 11th-gen+ Core iGPU & Arc).");
            w.WriteLine("Usage: XiaomiDimming.exe <command> [--json]");
            w.WriteLine("Commands:");
            w.WriteLine("  status   Read current hardware Local Dimming mode & SC2E registers (read-only)");
            w.WriteLine("  probe    Full read-only monitor, EDID, VCP, panel ID & firmware gate diagnostics");
            w.WriteLine("  toggle   Flip Off <-> High (or Medium/Low, based on Toggle Target setting)");
            w.WriteLine("  high     Switch Local Dimming to High");
            w.WriteLine("  medium   Switch Local Dimming to Medium");
            w.WriteLine("  low      Switch Local Dimming to Low");
            w.WriteLine("  off      Switch Local Dimming to Off");
            w.WriteLine("Exit codes: 0=ok, 1=error, 2=usage, 3=not-found, 4=firmware/policy, 5=timeout/protocol, 6=partial-state");
        }

        private static void WriteProbeText(TextWriter stdout, TextWriter stderr, OperationResult res)
        {
            if (!res.Success && res.GateResult == null && res.Snapshot == null)
            {
                stderr.WriteLine("Probe failed [" + res.ErrorKind + "]: " + res.Message);
                return;
            }

            Version ver = Assembly.GetExecutingAssembly().GetName().Version;
            var g = res.GateResult;
            string edidLabel = (g != null && !string.IsNullOrEmpty(g.EdidModel)) ? g.EdidModel : "XMI27B2";
            string edidDesc = edidLabel == "XMIB015"
                ? "XMIB015 (Redmi G Pro 27 CN - 00 FF FF FF FF FF FF 00 61 A9 15 B0)"
                : "XMI27B2 (Xiaomi G Pro 27i Global - 00 FF FF FF FF FF FF 00 61 A9 B2 27)";

            stdout.WriteLine("=== Xiaomi/Redmi G Pro 27i Read-Only Probe ===");
            stdout.WriteLine("App Version : " + (ver != null ? ver.ToString() : "unknown"));
            stdout.WriteLine("EDID Match  : " + edidDesc);
            stdout.WriteLine("GPU Vendor  : " + res.GpuVendor);
            stdout.WriteLine("Connector   : " + res.Connector);

            if (g != null)
            {
                stdout.WriteLine(string.Format("VCP 0xC9    : {0} (cur=0x{1:X4}, raw=[{2}])",
                    g.HasC9 ? "OK" : "FAIL", g.VcpC9, g.RawC9Hex));
                stdout.WriteLine(string.Format("VCP 0xC8    : {0} (cur=0x{1:X4}, Controller Type)",
                    g.HasC8 ? "OK" : "FAIL", g.VcpC8));
                stdout.WriteLine(string.Format("VCP 0xC6    : {0} (cur=0x{1:X4}, App Enable Key)",
                    g.HasC6 ? "OK" : "FAIL", g.VcpC6));
                stdout.WriteLine(string.Format("VCP 0xFD    : {0} (cur=0x{1:X4}, Vendor VCP)",
                    g.HasFD ? "OK" : "FAIL", g.VcpFD));
                stdout.WriteLine(string.Format("CMD CC 36   : '{0}'", g.PanelId));
                stdout.WriteLine(string.Format("CC 36 Raw   : [{0}]", g.RawPanelHex));
                stdout.WriteLine(string.Format("SC2E Sig    : 48=0x{0:X2} B0=0x{1:X2} 79=0x{2:X2}",
                    g.Sig48, g.SigB0, g.Reg79));
                stdout.WriteLine(string.Format("Gate Verdict: {0} (Profile='{1}', Override={2}) - {3}",
                    g.Passed ? "PASS (writes permitted)" : "FAIL (read-only mode)",
                    g.MatchedProfileName, g.UsedUnverifiedOverride, g.Reason));
            }

            if (res.Snapshot != null)
            {
                stdout.WriteLine(string.Format("LD State    : {0}", res.Snapshot.State.ToString().ToUpperInvariant()));
                stdout.WriteLine(string.Format("LD Regs     : [{0}]", res.Snapshot.FormatRegisters()));
                if (res.Snapshot.HasBacklightInfo)
                {
                    int bit2 = (res.Snapshot.BlModeGpio & 0x04) != 0 ? 1 : 0;
                    stdout.WriteLine(string.Format("BL Mode/Str : RIU_042C=0x{0:X2} (bit2={1}, {2}) SC2E_4B=0x{3:X2}",
                        res.Snapshot.BlModeGpio, bit2, bit2 == 1 ? "LD-SPI" : "Global-PWM", res.Snapshot.GlobalStrength));
                }
            }
            if (res.Stats != null)
            {
                stdout.WriteLine(string.Format("Timing/Stats: elapsed={0}ms primes={1} primeRetries={2} fastProbes={3} readRetries={4}",
                    res.Stats.ElapsedMs, res.Stats.PrimeCalls, res.Stats.PrimeRetries,
                    res.Stats.FastProbes, res.Stats.ReadRetries));
            }
            if (!res.Success)
            {
                stderr.WriteLine("Probe error [" + res.ErrorKind + "]: " + res.Message);
            }
        }

        private static string JsonStr(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\b') sb.Append("\\b");
                else if (c == '\f') sb.Append("\\f");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.AppendFormat("\\u{0:X4}", (int)c);
                else sb.Append(c);
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static void WriteJsonOutput(TextWriter w, string command, OperationResult res)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"command\":").Append(JsonStr(command)).Append(',');
            sb.Append("\"success\":").Append(res.Success ? "true" : "false").Append(',');
            sb.Append("\"exitCode\":").Append(res.Success ? 0 : ExitCodeForError(res.ErrorKind)).Append(',');
            sb.Append("\"errorKind\":").Append(JsonStr(res.ErrorKind.ToString())).Append(',');
            sb.Append("\"shortReason\":").Append(JsonStr(res.ShortReason)).Append(',');
            sb.Append("\"message\":").Append(JsonStr(res.Message)).Append(',');
            sb.Append("\"gpuVendor\":").Append(JsonStr(res.GpuVendor)).Append(',');
            sb.Append("\"connector\":").Append(JsonStr(res.Connector)).Append(',');
            sb.Append("\"state\":").Append(JsonStr(res.State.ToString().ToLowerInvariant())).Append(',');

            if (res.Snapshot != null)
            {
                sb.Append("\"registers\":{");
                sb.AppendFormat("\"4A\":\"{0:X2}\",\"8C\":\"{1:X2}\",\"78\":\"{2:X2}\",\"79\":\"{3:X2}\",\"3E\":\"{4:X2}\",\"87\":\"{5:X2}\",\"49\":\"{6:X2}\"",
                    res.Snapshot.R4A, res.Snapshot.R8C, res.Snapshot.R78, res.Snapshot.R79,
                    res.Snapshot.R3E, res.Snapshot.R87, res.Snapshot.R49);
                sb.Append("},");
            }
            else
            {
                sb.Append("\"registers\":null,");
            }

            if (res.GateResult != null)
            {
                var g = res.GateResult;
                sb.Append("\"gate\":{");
                sb.Append("\"passed\":").Append(g.Passed ? "true" : "false").Append(',');
                sb.Append("\"edidModel\":").Append(JsonStr(g.EdidModel)).Append(',');
                sb.Append("\"override\":").Append(g.UsedUnverifiedOverride ? "true" : "false").Append(',');
                sb.Append("\"profile\":").Append(JsonStr(g.MatchedProfileName)).Append(',');
                sb.Append("\"reason\":").Append(JsonStr(g.Reason)).Append(',');
                sb.Append("\"panelId\":").Append(JsonStr(g.PanelId)).Append(',');
                sb.Append("\"rawPanelHex\":").Append(JsonStr(g.RawPanelHex)).Append(',');
                sb.Append("\"vcpC9\":").Append(JsonStr(string.Format("0x{0:X4}", g.VcpC9))).Append(',');
                sb.Append("\"rawC9Hex\":").Append(JsonStr(g.RawC9Hex)).Append(',');
                sb.Append("\"vcpC8\":").Append(JsonStr(string.Format("0x{0:X4}", g.VcpC8))).Append(',');
                sb.Append("\"vcpC6\":").Append(JsonStr(string.Format("0x{0:X4}", g.VcpC6))).Append(',');
                sb.Append("\"vcpFD\":").Append(JsonStr(string.Format("0x{0:X4}", g.VcpFD))).Append(',');
                sb.Append("\"sig48\":").Append(JsonStr(string.Format("0x{0:X2}", g.Sig48))).Append(',');
                sb.Append("\"sigB0\":").Append(JsonStr(string.Format("0x{0:X2}", g.SigB0))).Append(',');
                sb.Append("\"reg79\":").Append(JsonStr(string.Format("0x{0:X2}", g.Reg79)));
                sb.Append("},");
            }
            else
            {
                sb.Append("\"gate\":null,");
            }

            var st = res.Stats ?? new OpStats();
            sb.Append("\"stats\":{");
            sb.AppendFormat("\"elapsedMs\":{0},\"primes\":{1},\"primeRetries\":{2},\"fastProbes\":{3},\"readRetries\":{4},\"writeRetries\":{5}",
                st.ElapsedMs, st.PrimeCalls, st.PrimeRetries, st.FastProbes, st.ReadRetries, st.WriteRetries);
            sb.Append("}");

            sb.Append('}');
            w.WriteLine(sb.ToString());
        }
    }
}
