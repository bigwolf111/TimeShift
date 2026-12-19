using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TimeShift.Core
{
    public enum SessionEventKind
    {
        Info,
        Launched,
        FileCreated,
        FileClosed,
        ProcessExited,
        Error
    }

    public sealed class SessionEvent
    {
        public SessionEventKind Kind;
        public int Pid;
        public string Path = "";
        public string Extension = "";
        public string Message = "";
        public DateTime SimulatedUtcTime;
        public long OriginalCreationFileTime;
        public bool TimestampWritten;
    }

    public sealed class LaunchOptions
    {
        public string ProgramPath;
        public string Arguments = "";
        public string WorkingDirectory;
        public string ExtensionFilter = "*";
        public DateTime BaseLocalTime;
        public bool TrackFiles = true;
        public bool WriteTimestamps = true;
        /// <summary>Folder that holds TimeShiftHook32/64.dll and TimeShiftInjector32/64.exe. Defaults to the app folder.</summary>
        public string ToolsDirectory;
        public string LogFilePath;
    }

    public sealed class LaunchResult
    {
        public bool Success;
        public int Pid;
        public string Error;
    }

    /// <summary>
    /// Drives one launch: starts the target suspended, injects the hook DLL, resumes it,
    /// receives file events from the DLL over a named pipe and rewrites NTFS timestamps on close.
    /// Events are raised on background threads.
    /// </summary>
    public sealed class SessionController : IDisposable
    {
        private readonly LaunchOptions _opt;
        private readonly TimeSimulator _sim;
        private readonly string _pipeShortName;
        private readonly string _pipeFullName;
        private readonly object _logLock = new object();
        private readonly ManualResetEventSlim _exited = new ManualResetEventSlim(false);

        private Thread _pipeThread;
        private IntPtr _hProcess = IntPtr.Zero;
        private IntPtr _hConfigMap = IntPtr.Zero;
        private int _pid;
        private volatile bool _processRunning;
        private volatile bool _stopping;
        private volatile bool _disposed;
        private bool _started;

        public event Action<SessionEvent> EventReceived;

        public SessionController(LaunchOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            _opt = options;
            if (string.IsNullOrEmpty(_opt.ExtensionFilter)) _opt.ExtensionFilter = "*";
            _sim = new TimeSimulator(options.BaseLocalTime);
            _pipeShortName = "TimeShift_" + Guid.NewGuid().ToString("N");
            _pipeFullName = @"\\.\pipe\" + _pipeShortName;
        }

        public TimeSimulator Simulator => _sim;
        public int ProcessId => _pid;
        public bool IsRunning => _processRunning;
        public LaunchOptions Options => _opt;
        public string PipeFullName => _pipeFullName;

        public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

        public LaunchResult Start()
        {
            if (_started) throw new InvalidOperationException("Session already started.");
            _started = true;

            string tools = string.IsNullOrEmpty(_opt.ToolsDirectory) ? AppDomain.CurrentDomain.BaseDirectory : _opt.ToolsDirectory;
            string exe = _opt.ProgramPath ?? "";
            if (exe.Length == 0 || !File.Exists(exe)) return Fail("找不到目标程序：" + exe);

            string exeFull;
            try { exeFull = Path.GetFullPath(exe); } catch (Exception ex) { return Fail("目标程序路径无效：" + ex.Message); }
            string workDir = string.IsNullOrEmpty(_opt.WorkingDirectory) ? Path.GetDirectoryName(exeFull) : _opt.WorkingDirectory;
            if (!Directory.Exists(workDir)) return Fail("工作目录不存在：" + workDir);

            AppendLog("准备启动: " + exeFull + " 参数=[" + (_opt.Arguments ?? "") + "] 工作目录=" + workDir);
            AppendLog("模拟起始时间(本地)=" + _sim.BaseLocalTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
                      " 扩展名过滤=" + _opt.ExtensionFilter + " 跟踪文件=" + _opt.TrackFiles + " 回写时间=" + _opt.WriteTimestamps);

            StartPipeThread();

            // 1. Create the target suspended.
            NativeMethods.PROCESS_INFORMATION pi;
            string err;
            if (!ProcessApi.CreateSuspended(exeFull, _opt.Arguments ?? "", workDir, out pi, out err))
            {
                return Fail(err);
            }
            _hProcess = pi.hProcess;
            _pid = pi.dwProcessId;

            // 2. Publish the hook configuration in session-local shared memory (bitness independent).
            string mapName = "Local\\TimeShift_Cfg_" + _pid.ToString(CultureInfo.InvariantCulture);
            if (!WriteConfig(mapName, out err))
            {
                KillSuspended(pi);
                return Fail(err);
            }

            // 3. Pick the hook DLL and injector helper that match the target architecture.
            ProcessArchitecture arch;
            try
            {
                arch = ProcessApi.DetectArchitecture(pi.hProcess);
            }
            catch (Exception ex)
            {
                KillSuspended(pi);
                return Fail(ex.Message);
            }

            bool isX86 = arch == ProcessArchitecture.X86;
            string hookDll = Path.Combine(tools, isX86 ? "TimeShiftHook32.dll" : "TimeShiftHook64.dll");
            string helper = Path.Combine(tools, isX86 ? "TimeShiftInjector32.exe" : "TimeShiftInjector64.exe");
            if (!File.Exists(hookDll)) { KillSuspended(pi); return Fail("缺少注入组件：" + hookDll); }
            if (!File.Exists(helper)) { KillSuspended(pi); return Fail("缺少注入辅助程序：" + helper); }

            // 4. Inject and initialize the hook DLL while the target is still suspended.
            if (!InjectorRunner.Run(helper, _pid, hookDll, mapName, out err))
            {
                KillSuspended(pi);
                return Fail("注入失败：" + err);
            }

            // 5. Resume the main thread. From this point the target sees the simulated clock.
            if (NativeMethods.ResumeThread(pi.hThread) == 0xFFFFFFFF)
            {
                int e = Marshal.GetLastWin32Error();
                KillSuspended(pi);
                return Fail(string.Format("恢复目标进程失败，Win32 错误 {0}。", e));
            }
            NativeMethods.CloseHandle(pi.hThread);
            _processRunning = true;

            StartWaitThread(pi.hProcess);

            AppendLog("已启动 PID=" + _pid + " 架构=" + arch);
            AppendLog("Hook 模块: " + hookDll);
            if (!string.IsNullOrEmpty(_opt.LogFilePath)) AppendLog("本次日志文件: " + _opt.LogFilePath);
            Raise(new SessionEvent
            {
                Kind = SessionEventKind.Launched,
                Pid = _pid,
                Message = exeFull,
                Path = exeFull,
                SimulatedUtcTime = _sim.GetSimulatedUtcNow()
            });

            return new LaunchResult { Success = true, Pid = _pid };
        }

        private static LaunchResult Fail(string message)
        {
            return new LaunchResult { Success = false, Error = message };
        }

        private void KillSuspended(NativeMethods.PROCESS_INFORMATION pi)
        {
            try { NativeMethods.TerminateProcess(pi.hProcess, 1); } catch { }
            if (pi.hThread != IntPtr.Zero) NativeMethods.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) NativeMethods.CloseHandle(pi.hProcess);
            _hProcess = IntPtr.Zero;
            _processRunning = false;
        }

        private bool WriteConfig(string mapName, out string error)
        {
            error = null;
            int size = Marshal.SizeOf(typeof(HookConfig));
            IntPtr hMap = NativeMethods.CreateFileMappingW(NativeMethods.INVALID_HANDLE_VALUE, IntPtr.Zero,
                NativeMethods.PAGE_READWRITE, 0, (uint)size, mapName);
            if (hMap == IntPtr.Zero)
            {
                error = "CreateFileMapping 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                return false;
            }
            IntPtr view = IntPtr.Zero;
            bool ok = false;
            try
            {
                view = NativeMethods.MapViewOfFile(hMap, NativeMethods.FILE_MAP_ALL_ACCESS, 0, 0, (UIntPtr)size);
                if (view == IntPtr.Zero)
                {
                    error = "MapViewOfFile 失败，Win32 错误 " + Marshal.GetLastWin32Error();
                    return false;
                }
                var cfg = new HookConfig
                {
                    Magic = HookConfig.MagicValue,
                    Version = HookConfig.CurrentVersion,
                    BaseFileTime = (ulong)_sim.BaseFileTime,
                    RealStartFileTime = (ulong)_sim.RealStartFileTime,
                    Flags = _opt.TrackFiles ? HookConfig.FlagTrackFiles : 0u,
                    Reserved = 0,
                    PipeName = _pipeFullName,
                    ExtFilter = _opt.ExtensionFilter
                };
                Marshal.StructureToPtr(cfg, view, false);
                ok = true;
                return true;
            }
            finally
            {
                if (view != IntPtr.Zero) NativeMethods.UnmapViewOfFile(view);
                // The named section must stay alive until the target has copied the config
                // (a section object is destroyed when its last handle is closed).
                if (ok) _hConfigMap = hMap;
                else NativeMethods.CloseHandle(hMap);
            }
        }

        private void StartWaitThread(IntPtr hProcess)
        {
            _waitThread = new Thread(() =>
            {
                NativeMethods.WaitForSingleObject(hProcess, NativeMethods.INFINITE);
                uint code = 0;
                NativeMethods.GetExitCodeProcess(hProcess, out code);
                NativeMethods.CloseHandle(hProcess);
                if (_hProcess == hProcess) _hProcess = IntPtr.Zero;
                _processRunning = false;
                _exited.Set();
                if (_disposed) return;
                AppendLog("目标进程已退出，退出码=" + code);
                Raise(new SessionEvent
                {
                    Kind = SessionEventKind.ProcessExited,
                    Pid = _pid,
                    Message = code.ToString(CultureInfo.InvariantCulture),
                    SimulatedUtcTime = _sim.GetSimulatedUtcNow()
                });
            });
            _waitThread.IsBackground = true;
            _waitThread.Name = "TimeShift.WaitExit";
            _waitThread.Start();
        }

        private Thread _waitThread;

        private void StartPipeThread()
        {
            _pipeThread = new Thread(PipeThreadProc);
            _pipeThread.IsBackground = true;
            _pipeThread.Name = "TimeShift.PipeServer";
            _pipeThread.Start();
        }

        private void PipeThreadProc()
        {
            while (!_stopping)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(_pipeShortName, PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.None, 8192, 8192))
                    {
                        server.WaitForConnection();
                        using (var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, true))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                HandlePipeLine(line);
                            }
                        }
                        server.Disconnect();
                    }
                }
                catch (Exception)
                {
                    if (_stopping) break;
                    Thread.Sleep(20);
                }
            }
        }

        private void HandlePipeLine(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 4) return;
            char kind = line[0];
            if (line[1] != '|') return;
            int second = line.IndexOf('|', 2);
            if (second < 0) return;
            int pid;
            int.TryParse(line.Substring(2, second - 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
            string path = line.Substring(second + 1);
            if (path.Length == 0) return;
            string ext = GetExtensionLower(path);

            if (kind == 'C')
            {
                AppendLog("新建文件 [" + ExtDisplay(ext) + "] " + path);
                Raise(new SessionEvent
                {
                    Kind = SessionEventKind.FileCreated,
                    Pid = pid,
                    Path = path,
                    Extension = ext,
                    Message = "新建文件",
                    SimulatedUtcTime = _sim.GetSimulatedUtcNow()
                });
            }
            else if (kind == 'X')
            {
                DateTime simUtc = _sim.GetSimulatedUtcNow();
                var ev = new SessionEvent
                {
                    Kind = SessionEventKind.FileClosed,
                    Pid = pid,
                    Path = path,
                    Extension = ext,
                    SimulatedUtcTime = simUtc
                };
                long originalCreation = 0;
                try
                {
                    FileTimes before = FileTimeWriter.Read(path);
                    originalCreation = before.CreationFileTime;
                    ev.OriginalCreationFileTime = originalCreation;
                }
                catch (Exception)
                {
                    // File may already be gone; timestamp write below reports the real failure.
                }

                if (_opt.WriteTimestamps)
                {
                    long ft = simUtc.ToFileTimeUtc();
                    int status = FileTimeWriter.SetAllTimes(path, ft);
                    if (status >= 0)
                    {
                        ev.TimestampWritten = true;
                        ev.Message = "时间戳已回写";
                        AppendLog(string.Format(CultureInfo.InvariantCulture,
                            "关闭并回写时间戳 {0} -> {1:yyyy-MM-dd HH:mm:ss.fff} (原创建时间 {2})",
                            path, simUtc.ToLocalTime(), FormatFileTime(originalCreation)));
                    }
                    else
                    {
                        ev.Message = string.Format(CultureInfo.InvariantCulture, "回写失败 0x{0:X8}", (uint)status);
                        AppendLog(string.Format(CultureInfo.InvariantCulture, "关闭文件但回写时间戳失败 {0} NTSTATUS=0x{1:X8}", path, (uint)status));
                    }
                }
                else
                {
                    ev.Message = "已关闭（未回写）";
                    AppendLog("关闭文件（未回写时间戳） " + path);
                }
                Raise(ev);
            }
        }

        private static string FormatFileTime(long ft)
        {
            if (ft <= 0) return "未知";
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture); }
            catch { return "未知"; }
        }

        public static string GetExtensionLower(string path)
        {
            try
            {
                int slash = path.LastIndexOfAny(new[] { '\\', '/' });
                int dot = path.LastIndexOf('.');
                if (dot <= slash || dot == path.Length - 1) return "";
                return path.Substring(dot).ToLowerInvariant();
            }
            catch
            {
                return "";
            }
        }

        public static string ExtDisplay(string ext) => string.IsNullOrEmpty(ext) ? "(无扩展名)" : ext;

        private void Raise(SessionEvent ev)
        {
            if (_disposed) return;
            var handler = EventReceived;
            if (handler == null) return;
            try { handler(ev); } catch { }
        }

        private void AppendLog(string text)
        {
            if (string.IsNullOrEmpty(_opt.LogFilePath) || _disposed) return;
            try
            {
                lock (_logLock)
                {
                    string dir = Path.GetDirectoryName(_opt.LogFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string sim = _sim.GetSimulatedLocalNow().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                    string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "] [模拟 " + sim + "] " + text + "\r\n";
                    File.AppendAllText(_opt.LogFilePath, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // Logging must never break the session.
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stopping = true;
            if (_hConfigMap != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_hConfigMap);
                _hConfigMap = IntPtr.Zero;
            }
            try
            {
                var t = _pipeThread;
                if (t != null && t.IsAlive)
                {
                    // Wake the blocked WaitForConnection by connecting a dummy client.
                    try
                    {
                        using (var c = new NamedPipeClientStream(".", _pipeShortName, PipeDirection.Out))
                        {
                            c.Connect(200);
                        }
                    }
                    catch { }
                    t.Join(1000);
                }
            }
            catch { }
            // Process/thread handles are owned by the wait thread; if the target still runs, the
            // wait thread ends when the process exits (or the OS frees handles at app exit).
        }
    }
}
