using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TimeProbe
{
    /// <summary>
    /// Test target. Writes the clock it observes and creates a few files with different
    /// extensions, then exits. Usage: TimeProbe.exe &lt;outputDir&gt; [sleepMs]
    /// </summary>
    internal static class Program
    {
        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemTime(out long fileTime);

        private static int Main(string[] args)
        {
            string dir = args.Length > 0 ? args[0] : Environment.CurrentDirectory;
            int sleepMs = 1200;
            if (args.Length > 1) int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out sleepMs);
            Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            DateTime local = DateTime.Now;
            DateTime utc = DateTime.UtcNow;
            long ntFt;
            NtQuerySystemTime(out ntFt);
            DateTime ntUtc = DateTime.FromFileTimeUtc(ntFt);
            sb.AppendLine("LOCAL=" + local.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            sb.AppendLine("UTC=" + utc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            sb.AppendLine("NTQUERY_UTC=" + ntUtc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            sb.AppendLine("IS64=" + (IntPtr.Size == 8 ? "1" : "0"));
            sb.AppendLine("T0=" + utc.Ticks.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(Path.Combine(dir, "probe_info.txt"), sb.ToString(), new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(dir, "a.txt"), "alpha", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "b.log"), "bravo", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "c.bin"), "charlie", new UTF8Encoding(false));

            Thread.Sleep(200);
            File.AppendAllText(Path.Combine(dir, "e.txt"), "echo", new UTF8Encoding(false));
            File.AppendAllText(Path.Combine(dir, "e.txt"), "echo2", new UTF8Encoding(false));

            Thread.Sleep(sleepMs);
            File.WriteAllText(Path.Combine(dir, "probe_later.txt"), "later", new UTF8Encoding(false));

            // Record a time after the last file was closed.
            long ntFt2;
            NtQuerySystemTime(out ntFt2);
            sb.Length = 0;
            sb.AppendLine("T1=" + ntFt2.ToString(CultureInfo.InvariantCulture));
            File.AppendAllText(Path.Combine(dir, "probe_info.txt"), sb.ToString(), new UTF8Encoding(false));
            return 0;
        }
    }
}
