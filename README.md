# TimeShift —— Windows 时间模拟启动器

TimeShift 是一个类似 RunAsDate 的 Windows 桌面工具：用指定的“模拟时间”启动目标程序，让目标程序看到一个从设定时刻开始、**按真实速度前进**的时钟（不冻结时间）；同时跟踪目标程序新建的文件（可按扩展名过滤），在文件关闭时把该文件的 NTFS 时间字段改写为当时的模拟时间。

主程序用 C# WinForms（.NET Framework 4.8）编写，核心的挂钩模块是用 C++ 编写的原生 DLL（基于 MinHook），通过远程线程注入目标进程。

> 详细设计见 [docs/详细设计文档.md](docs/详细设计文档.md)，开发过程与问题记录见 [docs/工作过程记录.md](docs/工作过程记录.md)。

## 功能特性

- **模拟时钟**：`模拟时间 = 起始时间 + (真实时间 - 启动时刻)`，以 1:1 的真实速度前进，与 RunAsDate 的“冻结时间”不同。
- **时间 API 挂钩**：在目标进程内挂接 `NtQuerySystemTime`、`GetSystemTimeAsFileTime`、`GetSystemTimePreciseAsFileTime`、`GetSystemTime`、`GetLocalTime`，覆盖 .NET、C/C++ 运行时、Win32 等常见取时方式；单调计数器（`QueryPerformanceCounter`、`GetTickCount` 等）保持真实值，不影响超时与休眠。
- **新建文件跟踪**：挂接 `NtCreateFile` / `NtClose`，识别目标进程真正新建（而非打开已有）的文件，支持按扩展名过滤（`*`、`.txt;.log`、`*.bin` 等写法）。
- **NTFS 时间回写**：文件关闭时用 `NtSetInformationFile` 把创建时间、修改时间、访问时间、变更时间（MFT ChangeTime）四个字段一次写为模拟时间，带共享冲突重试；不改动文件内容。
- **32/64 位支持**：`TimeShift32.exe` 与 `TimeShift64.exe` 都能启动 32 位和 64 位目标程序（自动选择对应位数的 Hook DLL 和注入辅助程序）。
- **事件记录**：界面实时列出新建/关闭/退出事件、按扩展名统计新建数量，并写入会话日志。
- **不依赖 .NET 的注入模块**：Hook 模块是原生 DLL + 静态 CRT，可注入任意语言编写的目标程序。

## 使用方法

### 直接运行

`dist/` 目录中已包含编译好的全部 7 个文件，放在同一目录后运行 `TimeShift64.exe`（或 `TimeShift32.exe`）即可。目标系统需要 .NET Framework 4.8（Windows 10 1903 及以上系统自带）。

### 操作步骤

1. **目标程序**：选择要启动的 `.exe`，可填写命令行参数和工作目录（留空则使用目标程序所在目录）。
2. **模拟时间**：选择起始时间（精确到秒），也可以点“设为当前时间”。界面上的“模拟时钟”会实时显示目标程序当前看到的时间。
3. **文件跟踪**（可选）：填写扩展名过滤串，例如 `*`（全部）、`.txt;.log`、`*.doc;*.xls`。
4. 勾选“跟踪新建文件”和“文件关闭时回写时间戳”。
5. 点击“启动”。目标程序以挂起方式创建，注入并装好 Hook 后再恢复运行，因此它从第一条指令起就只看到模拟时间。
6. 在“事件记录”中查看新建文件、关闭回写结果（蓝色成功、红色失败）、进程退出；“按扩展名统计”显示各类新建文件数量。

### 注意

- 启动后目标程序的时钟已经固定为“起始时间 + 已经过的时间”，再次启动需要重新选择起始时间。
- 关闭主窗口时如果目标程序仍在运行，会弹出确认框；退出后不再记录事件，也不再回写时间戳。
- 会话日志保存在 `%LOCALAPPDATA%\TimeShift\logs\session_yyyyMMdd_HHmmss.log`。

## 工作原理

```
TimeShift32/64.exe (WinForms)
   │  1. CreateProcess(CREATE_SUSPENDED) 创建挂起的目标进程
   │  2. 共享内存 Local\TimeShift_Cfg_<pid> 写入配置（起始时间、过滤串、管道名）
   │  3. TimeShiftInjector32/64.exe 远程注入 TimeShiftHook32/64.dll 并调用 TimeShiftInit
   │  4. ResumeThread 恢复目标主线程
   ▼
目标进程 + TimeShiftHook DLL
   ├─ MinHook 挂接时间 API → 返回模拟时间
   ├─ MinHook 挂接 NtCreateFile / NtClose → 跟踪新建文件
   └─ 命名管道上报：C|pid|path（新建）、X|pid|path（关闭）
   ▼
TimeShift 主程序收到关闭事件 → NtSetInformationFile 改写四个 NTFS 时间字段
```

关键设计：

- **先挂起、再注入、后恢复**：保证目标程序启动阶段读到的也是模拟时间。
- **同位数注入**：`TimeShiftInjector32/64.exe` 与目标位数一致，用自身进程里的 `LoadLibraryW` 地址作为远程线程入口。
- **动态 TLS 防重入**：Hook 内使用 `TlsAlloc` 动态 TLS 槽，避免静态 TLS 在已存在的加载器线程上崩溃。
- **管道异步队列**：Hook 业务线程只入队，独立工作线程写管道；目标进程退出时在 `DLL_PROCESS_DETACH` 中刷出剩余事件。

## 目录结构

```
TimeShift.sln                  VS 2022 解决方案
build/build.ps1                一键构建脚本
src/
  TimeShift.App/               WinForms 主程序（x86/x64）
  TimeShift.Core/              核心类库：模拟时钟、进程启动、注入调度、管道、时间回写
  TimeShift.Injector/          注入辅助程序（x86/x64）
  TimeShift.Hook/              原生 C++ Hook DLL（Win32/x64），内置 MinHook 1.3.4 源码
tests/
  TimeProbe/                   测试用目标程序
  TimeShift.TestRunner/        端到端测试
dist/                          编译产物（32/64 位可执行文件与 DLL）
docs/                          详细设计文档、工作过程记录
```

## 编译环境

| 项目 | 要求 |
| --- | --- |
| 操作系统 | Windows 10/11（x64） |
| IDE / 工具链 | Visual Studio 2022（含“使用 C++ 的桌面开发”和“.NET 桌面开发”工作负载），C++ 工具集 v143 |
| Windows SDK | 10.0.26100 或更新（工程按 `WindowsTargetPlatformVersion=10.0` 取最新已安装 SDK） |
| .NET Framework | 4.8 开发包（.NET Framework 4.8 Developer Pack） |
| PowerShell | Windows PowerShell 5.1（构建脚本兼容） |
| 第三方库 | MinHook 1.3.4，源码已内置在 `src/TimeShift.Hook/third_party/minhook/`，无需额外下载 |

C# 工程使用 SDK 风格项目（`Microsoft.NET.Sdk`，`TargetFramework=net48`），不需要 NuGet 包；Hook DLL 使用静态 CRT（/MT），不依赖 VC++ 运行库。

### 构建

在仓库根目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build\build.ps1
```

脚本会自动定位 VS 2022 的 MSBuild，依次构建 Hook DLL（Win32、x64）和 4 个 C# 工程（x86、x64），最后把 7 个产物复制到 `dist\`：

| 文件 | 说明 |
| --- | --- |
| `TimeShift32.exe` / `TimeShift64.exe` | 主程序（32 位 / 64 位） |
| `TimeShift.Core.dll` | 核心类库（AnyCPU） |
| `TimeShiftHook32.dll` / `TimeShiftHook64.dll` | 注入目标进程的 Hook 模块 |
| `TimeShiftInjector32.exe` / `TimeShiftInjector64.exe` | 同位数注入辅助程序 |

也可以用 VS 2022 直接打开 `TimeShift.sln` 构建（平台映射：x64、x86→Hook 的 Win32）。

### 运行测试

```text
tests\TimeShift.TestRunner\bin\x64\Release\net48\TimeShift.TestRunner.exe tests\TimeProbe\bin\x64\Release\net48\TimeProbe.exe dist
```

端到端测试会用真实的目标程序验证模拟时钟、时间前进、新建文件跟踪、NTFS 时间回写和过滤规则（TestRunner 与 TimeProbe 各分 x64/x86 共 4 种组合）。测试以基准时间 2020-01-02 03:04:05 启动探针程序，期望 24 项断言全部通过、退出码为 0。

## 限制与注意事项

- 只跟踪通过 `NtCreateFile` 创建的文件；直接用 `NtOpenFile` 或更底层方式创建的文件不会被记录，目录创建不跟踪。
- 时间挂钩依赖 MinHook 改写 ntdll/kernel32 函数入口；带反注入/完整性保护或内核驱动的程序、受保护进程（PPL）可能无法注入。
- 模拟时钟只影响进程内通过上述 API 读取的时间；内核时间、其他进程、直接读取硬件时钟的第三方库不受影响。
- 时间戳回写在主程序收到关闭事件后执行，通常比目标程序实际关闭时刻晚几毫秒到几十毫秒；目标程序被强制结束而来不及关闭句柄时，这些文件不会触发回写。
- 界面文字为中文，未做多语言和高 DPI 适配。
- 本项目仅供学习与个人使用；请遵守目标软件的用户协议与当地法律法规。

## 许可证

本项目基于 [MIT License](LICENSE) 开源，版权所有 (c) 2026 bigwolf111。

内置的 MinHook 1.3.4 同样使用 MIT License，见 `src/TimeShift.Hook/third_party/minhook/LICENSE.txt`。
