using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace TimeShift.Core
{
    /// <summary>
    /// Runs the native helper TimeShiftInjector32/64.exe. The helper has the same bitness as the
    /// target process, so it can use its own kernel32!LoadLibraryW address for CreateRemoteThread.
    /// </summary>
    internal static class InjectorRunner
    {
        public static bool Run(string helperExe, int pid, string hookDllPath, string configMappingName, out string error)
        {
            error = null;
            var psi = new ProcessStartInfo
            {
                FileName = helperExe,
                Arguments = string.Format(CultureInfo.InvariantCulture, "{0} \"{1}\" \"{2}\"", pid, hookDllPath, configMappingName),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(helperExe)
            };
            using (var p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(20000))
                {
                    try { p.Kill(); } catch { }
                    error = "注入辅助程序超时未返回。";
                    return false;
                }
                if (p.ExitCode != 0)
                {
                    error = string.IsNullOrWhiteSpace(stderr) ? ("注入辅助程序返回错误码 " + p.ExitCode) : stderr.Trim();
                    if (!string.IsNullOrWhiteSpace(stdout)) error += " (" + stdout.Trim() + ")";
                    return false;
                }
                return true;
            }
        }
    }
}
