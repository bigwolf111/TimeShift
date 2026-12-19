using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TimeShift.Core;

namespace TimeShift.TestRunner
{
    /// <summary>
    /// End-to-end test: TimeShift.TestRunner.exe &lt;TimeProbe.exe&gt; &lt;toolsDir&gt;
    /// Starts the probe through SessionController, checks the simulated clock seen by the
    /// target, the file events and the NTFS timestamps rewritten on file close.
    /// </summary>
    internal static class Program
    {
        private static int _failures;
        private static readonly List<string> Report = new List<string>();

        private static void Check(bool condition, string name, string detail = "")
        {
            if (condition)
            {
                Report.Add("PASS  " + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
            }
            else
            {
                _failures++;
                Report.Add("FAIL  " + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
            }
        }

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: TimeShift.TestRunner.exe <TimeProbe.exe> <toolsDir>");
                return 2;
            }
            string probe = Path.GetFullPath(args[0]);
            string tools = Path.GetFullPath(args[1]);
            string work = Path.Combine(Path.GetTempPath(), "TimeShiftTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            Console.WriteLine("工作目录: " + work);
            Console.WriteLine("探针: " + probe + "  组件目录: " + tools);

            try
            {
                return Run(probe, tools, work);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("测试异常: " + ex);
                return 3;
            }
            finally
            {
                if (Environment.GetEnvironmentVariable("TS_KEEP") != "1")
                {
                    try { Directory.Delete(work, true); } catch { }
                }
            }
        }

        private static int Run(string probe, string tools, string work)
        {
            // Base time: 2020-01-02 03:04:05 local, wall time without zone info.
            var baseLocal = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
            long baseUtcFt = TimeZoneInfo.ConvertTimeToUtc(baseLocal).ToFileTimeUtc();
            long realNowFt = TimeSimulator.GetRealFileTime();

            var options = new LaunchOptions
            {
                ProgramPath = probe,
                Arguments = "\"" + work + "\" 1200",
                WorkingDirectory = work,
                ExtensionFilter = ".txt;.log",
                BaseLocalTime = baseLocal,
                TrackFiles = true,
                WriteTimestamps = true,
                ToolsDirectory = tools,
                LogFilePath = Path.Combine(work, "session.log")
            };

            var events = new List<SessionEvent>();
            LaunchResult result;
            using (var session = new SessionController(options))
            {
                session.EventReceived += ev => { lock (events) events.Add(ev); };
                result = session.Start();
                Check(result.Success, "启动并注入目标进程", result.Success ? "PID=" + result.Pid : result.Error);
                if (!result.Success)
                {
                    Dump();
                    return 1;
                }
                bool exited = session.WaitForExit(60000);
                Check(exited, "目标进程在 60 秒内退出");
                // Give the pipe thread time to deliver the last events.
                Thread.Sleep(800);
            }

            // ---- 1. Clock observed by the target ----
            string infoPath = Path.Combine(work, "probe_info.txt");
            Check(File.Exists(infoPath), "探针生成了 probe_info.txt");
            var info = new Dictionary<string, string>();
            if (File.Exists(infoPath))
            {
                foreach (var line in File.ReadAllLines(infoPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) info[line.Substring(0, eq)] = line.Substring(eq + 1);
                }
            }

            DateTime local, utc, ntUtc;
            ParseLocal(info, "LOCAL", out local);
            ParseUtc(info, "UTC", out utc);
            ParseUtc(info, "NTQUERY_UTC", out ntUtc);
            long ntNow = TimeSimulator.GetRealFileTime();
            double elapsed = (ntNow - realNowFt) / 1e7;
            DateTime expectedLocalAtStart = baseLocal.AddSeconds(Math.Max(0, elapsed - 30));
            DateTime expectedLocalNow = baseLocal.AddSeconds(elapsed);

            Check(local >= expectedLocalAtStart && local <= expectedLocalNow.AddSeconds(5), "GetLocalTime/DateTime.Now 为模拟时间",
                "探针=" + Fmt(local) + " 期望区间=[" + Fmt(expectedLocalAtStart) + ", " + Fmt(expectedLocalNow) + "]");
            Check(utc.Year == baseLocal.Year && utc >= baseLocal.AddSeconds(-5).AddHours(-14) && utc <= expectedLocalNow.AddHours(14),
                "GetSystemTime/DateTime.UtcNow 为模拟时间", "探针=" + Fmt(utc));
            Check(ntUtc.Year == baseLocal.Year && Math.Abs((ntUtc - utc).TotalSeconds) < 5,
                "NtQuerySystemTime 为模拟时间", "探针=" + Fmt(ntUtc));

            // Clock advances: e.txt appended after 200 ms, probe_later.txt after another 1200 ms.
            DateTime aLocal, bLocal, cLocal, eLocal, laterLocal, infoLocal;
            var ftA = TryReadTimes(Path.Combine(work, "a.txt"), out aLocal);
            var ftB = TryReadTimes(Path.Combine(work, "b.log"), out bLocal);
            var ftC = TryReadTimes(Path.Combine(work, "c.bin"), out cLocal);
            var ftE = TryReadTimes(Path.Combine(work, "e.txt"), out eLocal);
            var ftL = TryReadTimes(Path.Combine(work, "probe_later.txt"), out laterLocal);
            var ftI = TryReadTimes(infoPath, out infoLocal);
            Check(ftA && ftB && ftC && ftE && ftL && ftI, "所有探针文件都存在");

            double toBaseA = (aLocal - baseLocal).TotalSeconds;
            Check(aLocal >= baseLocal.AddSeconds(-1) && aLocal <= expectedLocalNow.AddSeconds(5),
                "a.txt 时间戳为模拟时间", "a.txt=" + Fmt(aLocal) + " 基准=" + Fmt(baseLocal));
            Check(laterLocal >= baseLocal.AddSeconds(1.0) && laterLocal <= expectedLocalNow.AddSeconds(5),
                "模拟时钟按真实速度前进（probe_later 晚于基准 ≥1s 且在合理区间内）",
                "与基准差=" + (laterLocal - baseLocal).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture) + "s");
            Check((laterLocal - aLocal).TotalSeconds >= 0.8, "probe_later.txt 比 a.txt 晚约 ≥0.8s",
                "差=" + (laterLocal - aLocal).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture) + "s");

            // c.bin is filtered out: its timestamps stay at real time.
            DateTime realLocal = DateTime.Now;
            Check(Math.Abs((cLocal - realLocal).TotalMinutes) < 10 && cLocal.Year == realLocal.Year,
                "c.bin 未纳入过滤，保持真实时间", "c.bin=" + Fmt(cLocal) + " 当前=" + Fmt(realLocal));

            // All four NTFS timestamps equal the simulated time (within a small tolerance).
            if (ftA)
            {
                var t = FileTimeWriter.Read(Path.Combine(work, "a.txt"));
                long simFt = TimeZoneInfo.ConvertTimeToUtc(aLocal).ToFileTimeUtc();
                // aLocal came from .ToLocalTime() with ms resolution; compare within 2 seconds.
                Check(Math.Abs(t.CreationFileTime - simFt) < 2e7 && Math.Abs(t.LastWriteFileTime - simFt) < 2e7 &&
                      Math.Abs(t.LastAccessFileTime - simFt) < 2e7 && Math.Abs(t.ChangeFileTime - simFt) < 2e7,
                    "a.txt 的创建/修改/访问/变更四个 NTFS 时间均已回写", t.ToString());
            }
            Check(Math.Abs(ftI ? (infoLocal - baseLocal).TotalSeconds : 999) < 30, "probe_info.txt 时间戳为模拟时间",
                "probe_info=" + Fmt(infoLocal));

            // ---- 2. File events ----
            List<SessionEvent> created, closedOk;
            lock (events)
            {
                created = events.Where(e => e.Kind == SessionEventKind.FileCreated).ToList();
                closedOk = events.Where(e => e.Kind == SessionEventKind.FileClosed && e.TimestampWritten).ToList();
            }
            Func<List<SessionEvent>, string, bool> hasCreated = (list, name) =>
                list.Any(e => string.Equals(Path.GetFileName(e.Path), name, StringComparison.OrdinalIgnoreCase));
            Check(hasCreated(created, "a.txt"), "事件: 记录新建 a.txt");
            Check(hasCreated(created, "b.log"), "事件: 记录新建 b.log");
            Check(hasCreated(created, "e.txt"), "事件: 记录新建 e.txt");
            Check(hasCreated(created, "probe_later.txt"), "事件: 记录新建 probe_later.txt");
            Check(hasCreated(created, "probe_info.txt"), "事件: 记录新建 probe_info.txt");
            Check(!hasCreated(created, "c.bin"), "事件: 不记录被过滤的 c.bin");
            Check(closedOk.Any(e => string.Equals(Path.GetFileName(e.Path), "a.txt", StringComparison.OrdinalIgnoreCase)), "事件: a.txt 关闭并回写时间戳");
            Check(closedOk.Any(e => string.Equals(Path.GetFileName(e.Path), "e.txt", StringComparison.OrdinalIgnoreCase)), "事件: e.txt 关闭并回写时间戳");
            Check(closedOk.Any(e => string.Equals(Path.GetFileName(e.Path), "probe_later.txt", StringComparison.OrdinalIgnoreCase)), "事件: probe_later.txt 关闭并回写时间戳（进程退出前刷出队列）");
            Check(!closedOk.Any(e => string.Equals(Path.GetFileName(e.Path), "c.bin", StringComparison.OrdinalIgnoreCase)), "事件: c.bin 不回写时间戳");
            var exitEv = events.FirstOrDefault(e => e.Kind == SessionEventKind.ProcessExited);
            Check(exitEv != null && exitEv.Message == "0", "事件: 收到进程退出事件（退出码 0）",
                exitEv == null ? "未收到退出事件" : "退出码=" + exitEv.Message);

            if (Environment.GetEnvironmentVariable("TS_KEEP") == "1")
            {
                var logPath = Path.Combine(work, "session.log");
                if (File.Exists(logPath)) { Console.WriteLine("---- session.log ----"); Console.WriteLine(File.ReadAllText(logPath)); }
            }
            Dump();
            return _failures == 0 ? 0 : 1;
        }

        private static void ParseLocal(Dictionary<string, string> d, string key, out DateTime value)
        {
            value = DateTime.MinValue;
            string s;
            if (d.TryGetValue(key, out s))
                DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
        }

        private static void ParseUtc(Dictionary<string, string> d, string key, out DateTime value)
        {
            value = DateTime.MinValue;
            string s;
            if (d.TryGetValue(key, out s))
                DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        }

        private static bool TryReadTimes(string path, out DateTime creationLocal)
        {
            creationLocal = DateTime.MinValue;
            if (!File.Exists(path)) return false;
            var t = FileTimeWriter.Read(path);
            creationLocal = DateTime.FromFileTimeUtc(t.CreationFileTime).ToLocalTime();
            return true;
        }

        private static string Fmt(DateTime d)
        {
            return d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        private static void Dump()
        {
            foreach (var line in Report) Console.WriteLine(line);
            Console.WriteLine(_failures == 0 ? "测试结果: 全部通过" : "测试结果: 失败 " + _failures + " 项");
        }
    }
}
