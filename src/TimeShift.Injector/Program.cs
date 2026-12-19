using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TimeShift.Injector
{
    /// <summary>
    /// TimeShiftInjector32.exe / TimeShiftInjector64.exe
    /// Injects the hook DLL into a suspended target process and calls its TimeShiftInit export.
    /// The caller (TimeShift) starts the matching-bitness helper, so the helper can use its own
    /// kernel32!LoadLibraryW address for CreateRemoteThread (same-bitness processes share the
    /// system DLL base addresses).
    /// Usage: TimeShiftInjector &lt;pid&gt; &lt;hookDllPath&gt; &lt;configMappingName&gt;
    /// Exit code 0 = success; error text goes to stderr.
    /// </summary>
    internal static class Program
    {
        private const uint PROCESS_CREATE_THREAD = 0x0002;
        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;

        private const uint WAIT_OBJECT_0 = 0;
        private const uint WAIT_TIMEOUT = 0x102;
        private const uint DONT_RESOLVE_DLL_REFERENCES = 0x1;
        private const uint TH32CS_SNAPMODULE = 0x00000008;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MODULEENTRY32W
        {
            public uint dwSize;
            public uint th32ModuleID;
            public uint th32ProcessID;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr modBaseAddr;
            public uint modBaseSize;
            public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, UIntPtr dwStackSize,
            IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint lpThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

        private static int Main(string[] args)
        {
            try
            {
                if (args.Length != 3)
                {
                    Console.Error.WriteLine("用法: TimeShiftInjector <pid> <hookDllPath> <configMappingName>");
                    return 2;
                }
                int pid = int.Parse(args[0], CultureInfo.InvariantCulture);
                string error;
                if (!Inject(pid, args[1], args[2], out error))
                {
                    Console.Error.WriteLine(error);
                    return 1;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("注入异常: " + ex.Message);
                return 1;
            }
        }

        private static bool WaitThread(IntPtr hThread, out uint exitCode, out string error)
        {
            exitCode = 0;
            error = null;
            uint wait = WaitForSingleObject(hThread, 15000);
            if (wait == WAIT_TIMEOUT)
            {
                error = "等待远程线程结束超时。";
                return false;
            }
            if (wait != WAIT_OBJECT_0)
            {
                error = "等待远程线程失败，Win32 错误 " + Marshal.GetLastWin32Error();
                return false;
            }
            if (!GetExitCodeThread(hThread, out exitCode))
            {
                error = "GetExitCodeThread 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }

        private static IntPtr FindRemoteModuleBase(int pid, string moduleFileName)
        {
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, (uint)pid);
            if (snap == new IntPtr(-1)) return IntPtr.Zero;
            try
            {
                var me = new MODULEENTRY32W();
                me.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                if (!Module32FirstW(snap, ref me)) return IntPtr.Zero;
                do
                {
                    if (string.Equals(me.szModule, moduleFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        return me.modBaseAddr;
                    }
                } while (Module32NextW(snap, ref me));
                return IntPtr.Zero;
            }
            finally
            {
                CloseHandle(snap);
            }
        }

        private static bool Inject(int pid, string dllPath, string configMappingName, out string error)
        {
            error = null;
            const uint access = PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ;
            IntPtr hProcess = OpenProcess(access, false, pid);
            if (hProcess == IntPtr.Zero)
            {
                error = "OpenProcess 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                return false;
            }
            IntPtr remoteMem = IntPtr.Zero;
            try
            {
                // 1. Write the DLL path into the target process.
                byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
                remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (UIntPtr)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remoteMem == IntPtr.Zero)
                {
                    error = "VirtualAllocEx 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }
                UIntPtr written;
                if (!WriteProcessMemory(hProcess, remoteMem, pathBytes, (UIntPtr)pathBytes.Length, out written) ||
                    written.ToUInt64() != (ulong)pathBytes.Length)
                {
                    error = "WriteProcessMemory 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }

                // 2. Remote LoadLibraryW(dllPath).
                IntPtr k32 = GetModuleHandleW("kernel32.dll");
                IntPtr pLoadLibraryW = GetProcAddress(k32, "LoadLibraryW");
                if (pLoadLibraryW == IntPtr.Zero)
                {
                    error = "无法解析 LoadLibraryW。";
                    return false;
                }
                uint tid;
                IntPtr hLoad = CreateRemoteThread(hProcess, IntPtr.Zero, UIntPtr.Zero, pLoadLibraryW, remoteMem, 0, out tid);
                if (hLoad == IntPtr.Zero)
                {
                    error = "CreateRemoteThread(LoadLibraryW) 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }
                try
                {
                    uint exitCode;
                    if (!WaitThread(hLoad, out exitCode, out error)) return false;
                    if (exitCode == 0)
                    {
                        error = "目标进程加载 Hook 模块失败（LoadLibraryW 返回 0）。目标进程可能有注入防护，或其位数与注入器不匹配。";
                        return false;
                    }
                }
                finally
                {
                    CloseHandle(hLoad);
                }

                // 3. The HMODULE from the remote thread is truncated to 32 bits in the exit code,
                //    which is wrong for x64 targets, so look the module base up in the target's module list.
                string moduleFileName = Path.GetFileName(dllPath);
                IntPtr remoteBase = FindRemoteModuleBase(pid, moduleFileName);
                if (remoteBase == IntPtr.Zero)
                {
                    error = "已加载 Hook 模块，但无法在目标进程模块列表中找到它：" + moduleFileName;
                    return false;
                }

                // 4. Locate the TimeShiftInit export by RVA (works across bitness) and call it remotely.
                IntPtr local = LoadLibraryExW(dllPath, IntPtr.Zero, DONT_RESOLVE_DLL_REFERENCES);
                if (local == IntPtr.Zero)
                {
                    error = "本地加载 Hook 模块以解析导出失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }
                IntPtr remoteInit;
                try
                {
                    IntPtr localProc = GetProcAddress(local, "TimeShiftInit");
                    if (localProc == IntPtr.Zero)
                    {
                        error = "Hook 模块缺少导出函数 TimeShiftInit。";
                        return false;
                    }
                    long rva = localProc.ToInt64() - local.ToInt64();
                    remoteInit = new IntPtr(unchecked((long)((ulong)remoteBase.ToInt64() + (ulong)rva)));
                }
                finally
                {
                    FreeLibrary(local);
                }

                IntPtr hInit = CreateRemoteThread(hProcess, IntPtr.Zero, UIntPtr.Zero, remoteInit, IntPtr.Zero, 0, out tid);
                if (hInit == IntPtr.Zero)
                {
                    error = "CreateRemoteThread(TimeShiftInit) 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }
                try
                {
                    uint initCode;
                    if (!WaitThread(hInit, out initCode, out error)) return false;
                    if (initCode != 1)
                    {
                        error = "Hook 模块初始化失败，返回码 " + initCode + " " + DescribeInitCode(initCode);
                        return false;
                    }
                }
                finally
                {
                    CloseHandle(hInit);
                }
                return true;
            }
            finally
            {
                if (remoteMem != IntPtr.Zero) VirtualFreeEx(hProcess, remoteMem, UIntPtr.Zero, MEM_RELEASE);
                CloseHandle(hProcess);
            }
        }

        private static string DescribeInitCode(uint code)
        {
            switch (code)
            {
                case 10: return "(无法打开共享配置内存)";
                case 11: return "(无法映射共享配置内存)";
                case 12: return "(配置魔数/版本不匹配)";
                case 13: return "(MinHook 初始化失败)";
                case 14: return "(安装时间 API Hook 失败)";
                case 15: return "(安装文件跟踪 Hook 失败)";
                default: return "";
            }
        }
    }
}
