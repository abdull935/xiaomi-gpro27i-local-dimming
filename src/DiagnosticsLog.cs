using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace XiaomiDimming
{
    public sealed class DiagnosticsLog
    {
        public const long DefaultMaxBytes = 256 * 1024; // 256 KB

        private readonly object sync = new object();
        private readonly string logPath;
        private readonly long maxBytes;

        public string LogPath { get { return logPath; } }

        public DiagnosticsLog(string path, long maxFileBytes)
        {
            logPath = path;
            maxBytes = maxFileBytes > 1024 ? maxFileBytes : DefaultMaxBytes;
        }

        public static DiagnosticsLog CreateDefault()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XiaomiDimming");
            return new DiagnosticsLog(Path.Combine(dir, "log.txt"), DefaultMaxBytes);
        }

        public void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            string line = string.Format("{0} [{1}] {2}",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                level ?? "INFO",
                message.Replace("\r", " ").Replace("\n", " | "));

            lock (sync)
            {
                Mutex logMutex = null;
                bool acquired = false;
                try
                {
                    try
                    {
                        bool created;
                        logMutex = DdcMutexFactory.OpenOrCreateCurrentUserMutex(
                            @"Local\XiaomiGPro27iLogLock_v1", false, out created);
                        try { acquired = logMutex.WaitOne(250); }
                        catch (AbandonedMutexException) { acquired = true; }
                    }
                    catch { }

                    string dir = Path.GetDirectoryName(logPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    RotateIfNeeded();
                    File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                    // Logging must never crash monitor operations or UI
                }
                finally
                {
                    if (logMutex != null)
                    {
                        if (acquired) { try { logMutex.ReleaseMutex(); } catch { } }
                        try { logMutex.Dispose(); } catch { }
                    }
                }
            }
        }

        public void Info(string message) { Write("INFO", message); }
        public void Warn(string message) { Write("WARN", message); }
        public void Error(string message) { Write("ERROR", message); }

        public void LogOperationResult(string operationName, OperationResult res)
        {
            if (res == null) return;
            string level = res.Success ? "INFO" : "ERROR";
            string snapText = res.Snapshot != null
                ? string.Format("State={0} [{1}]", res.Snapshot.State, res.Snapshot.FormatRegisters())
                : "State=None";
            string gateText = res.GateResult != null
                ? string.Format("Gate={0}({1})", res.GateResult.Passed ? "PASS" : "FAIL",
                    res.GateResult.UsedUnverifiedOverride ? "OVERRIDE" : res.GateResult.MatchedProfileName)
                : "Gate=Cached/NA";
            string statsText = res.Stats != null
                ? string.Format("elapsed={0}ms primes={1} primeRetries={2} probes={3} rRetries={4} wRetries={5}",
                    res.Stats.ElapsedMs, res.Stats.PrimeCalls, res.Stats.PrimeRetries,
                    res.Stats.FastProbes, res.Stats.ReadRetries, res.Stats.WriteRetries)
                : "stats=NA";

            string msg = string.Format("Op={0} Success={1} Kind={2} GPU={3}/{4} {5} {6} {7}",
                operationName, res.Success, res.ErrorKind,
                string.IsNullOrEmpty(res.GpuVendor) ? "-" : res.GpuVendor,
                string.IsNullOrEmpty(res.Connector) ? "-" : res.Connector,
                snapText, gateText, statsText);

            if (!res.Success && !string.IsNullOrEmpty(res.Message))
                msg += " Msg=" + res.Message;

            Write(level, msg);

            if (res.GateResult != null && res.GateResult.UsedUnverifiedOverride)
            {
                Write("WARN", "UNVERIFIED FIRMWARE OVERRIDE ACTIVE: " + res.GateResult.Reason);
            }
        }

        public string[] GetLastLines(int maxLines)
        {
            const long MaxTailBytes = 64 * 1024; // Bound UI-thread memory even if rotation ever lagged (#23).
            if (maxLines <= 0) return new string[0];
            lock (sync)
            {
                try
                {
                    if (!File.Exists(logPath)) return new string[0];
                    var lines = new List<string>();
                    using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        bool seeked = false;
                        if (fs.Length > MaxTailBytes)
                        {
                            fs.Seek(-MaxTailBytes, SeekOrigin.End);
                            seeked = true;
                        }
                        using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                        {
                            if (seeked) sr.ReadLine(); // Discard partial first line after mid-file seek
                            string ln;
                            while ((ln = sr.ReadLine()) != null)
                                lines.Add(ln);
                        }
                    }
                    if (lines.Count <= maxLines) return lines.ToArray();
                    return lines.GetRange(lines.Count - maxLines, maxLines).ToArray();
                }
                catch
                {
                    return new string[0];
                }
            }
        }

        private void RotateIfNeeded()
        {
            if (!File.Exists(logPath)) return;
            var fi = new FileInfo(logPath);
            if (fi.Length < maxBytes) return;

            string oldPath = logPath + ".old";
            if (File.Exists(oldPath))
                File.Delete(oldPath);
            File.Move(logPath, oldPath);
        }
    }
}
