// TimeShiftHook32.dll / TimeShiftHook64.dll
// Injected into the target process. Exports:
//   int  __cdecl TimeShiftInit(void)      -> 1 on success, >1 = failure stage code
//   uint32_t __cdecl TimeShiftGetVersion(void)
#include <windows.h>
#include <stdint.h>
#include "HookConfig.h"
#include "MinHook.h"
#include "TimeSim.h"
#include "FileTracker.h"
#include "Ipc.h"
#include "TlsGuard.h"

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
        TlsGuard_Init();
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        // Send events that were raised just before the target exited.
        Ipc_Flush(500);
    }
    return TRUE;
}

extern "C" __declspec(dllexport) int __cdecl TimeShiftInit(void)
{
    static volatile LONG initialized = 0;
    if (InterlockedCompareExchange(&initialized, 1, 0) != 0) return 1;
    // A second call while the first is still running is not expected (the injector waits),
    // so returning 1 here is safe.

    TlsGuard_Init();
    wchar_t mapName[64];
    wsprintfW(mapName, L"Local\\TimeShift_Cfg_%u", (unsigned)GetCurrentProcessId());
    HANDLE hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, mapName);
    if (!hMap) return 10;

    const TimeShiftHookConfig* view = (const TimeShiftHookConfig*)MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, sizeof(TimeShiftHookConfig));
    if (!view)
    {
        CloseHandle(hMap);
        return 11;
    }
    TimeShiftHookConfig cfg = *view; // local copy; wide strings are inline arrays
    UnmapViewOfFile(view);
    CloseHandle(hMap);

    if (cfg.magic != TIMESHIFT_CFG_MAGIC || cfg.version != TIMESHIFT_CFG_VERSION) return 12;
    cfg.pipeName[TIMESHIFT_PIPE_MAX - 1] = 0;
    cfg.extFilter[TIMESHIFT_EXTFILTER_MAX - 1] = 0;

    if (MH_Initialize() != MH_OK) return 13;

    TimeSim_Init(cfg.baseFileTime, cfg.realStartFileTime);
    if (!TimeSim_InstallHooks()) return 14;

    Ipc_Start(cfg.pipeName);
    if (!FileTracker_Install(&cfg)) return 15;

    return 1;
}

extern "C" __declspec(dllexport) uint32_t __cdecl TimeShiftGetVersion(void)
{
    return TIMESHIFT_CFG_VERSION;
}
