using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TimeShift.Core
{
    public enum ProcessArchitecture
    {
        X86,
        X64
    }

    internal static class ProcessApi
    {
        /// <summary>Creates the target process suspended so that hooks are in place before its first instruction runs.</summary>
        public static bool CreateSuspended(string exePath, string arguments, string workingDirectory,
            out NativeMethods.PROCESS_INFORMATION pi, out string error)
        {
            pi = new NativeMethods.PROCESS_INFORMATION();
            var si = new NativeMethods.STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(NativeMethods.STARTUPINFO));
            string cmd = "\"" + exePath + "\"" + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments);
            var cmdBuffer = new StringBuilder(cmd, 32768);
            bool ok = NativeMethods.CreateProcessW(exePath, cmdBuffer, IntPtr.Zero, IntPtr.Zero, false,
                NativeMethods.CREATE_SUSPENDED | NativeMethods.CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero,
                workingDirectory, ref si, out pi);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                error = string.Format("CreateProcess 失败 (Win32 错误 {0}): {1}", err, exePath);
                return false;
            }
            error = null;
            return true;
        }

        /// <summary>Returns the bitness of the target process, or throws if the target CPU type is not supported.</summary>
        public static ProcessArchitecture DetectArchitecture(IntPtr hProcess)
        {
            // Windows 10 1709+: IsWow64Process2 tells the target architecture directly.
            try
            {
                ushort processMachine, nativeMachine;
                if (NativeMethods.IsWow64Process2(hProcess, out processMachine, out nativeMachine))
                {
                    if (processMachine == NativeMethods.IMAGE_FILE_MACHINE_I386) return ProcessArchitecture.X86;
                    if (processMachine != 0)
                    {
                        throw new NotSupportedException(string.Format("不支持的目标进程架构 (machine=0x{0:X4})。", processMachine));
                    }
                    if (nativeMachine == NativeMethods.IMAGE_FILE_MACHINE_AMD64) return ProcessArchitecture.X64;
                    if (nativeMachine == NativeMethods.IMAGE_FILE_MACHINE_I386) return ProcessArchitecture.X86;
                    throw new NotSupportedException(string.Format("不支持的目标系统架构 (machine=0x{0:X4})。", nativeMachine));
                }
            }
            catch (EntryPointNotFoundException)
            {
                // Older Windows: fall through to IsWow64Process.
            }

            NativeMethods.SYSTEM_INFO sys;
            NativeMethods.GetNativeSystemInfo(out sys);
            if (sys.wProcessorArchitecture == NativeMethods.PROCESSOR_ARCHITECTURE_INTEL) return ProcessArchitecture.X86;
            if (sys.wProcessorArchitecture != NativeMethods.PROCESSOR_ARCHITECTURE_AMD64)
            {
                throw new NotSupportedException(string.Format("不支持的系统架构 (0x{0:X4})。", sys.wProcessorArchitecture));
            }
            bool wow;
            if (!NativeMethods.IsWow64Process(hProcess, out wow))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(string.Format("IsWow64Process 失败 (Win32 错误 {0})。", err));
            }
            return wow ? ProcessArchitecture.X86 : ProcessArchitecture.X64;
        }
    }
}
