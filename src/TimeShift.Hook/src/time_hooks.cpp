// Time API hooks installed inside the target process.
// Simulated clock: simulated = base + (realNow - realStart). The clock advances at 1:1 real speed.
#include "TimeSim.h"
#include "TlsGuard.h"
#include "MinHook.h"
#include <windows.h>
#include <stdint.h>

typedef LONG(NTAPI* NtQuerySystemTime_t)(PLARGE_INTEGER);
typedef void(WINAPI* GetSystemTimeAsFileTime_t)(LPFILETIME);
typedef void(WINAPI* GetSystemTimePreciseAsFileTime_t)(LPFILETIME);
typedef void(WINAPI* GetSystemTime_t)(LPSYSTEMTIME);
typedef void(WINAPI* GetLocalTime_t)(LPSYSTEMTIME);

static uint64_t g_baseFt = 0;
static uint64_t g_realStartFt = 0;
static NtQuerySystemTime_t g_realNtQuerySystemTime = nullptr;
static bool g_timeReady = false;

// Real wall clock in UTC FILETIME. The trampoline executes the original syscall stub,
// so this never passes through our own hook.
static uint64_t RealNow()
{
    if (!g_realNtQuerySystemTime) return 0;
    LARGE_INTEGER li;
    li.QuadPart = 0;
    g_realNtQuerySystemTime(&li);
    return (uint64_t)li.QuadPart;
}

void TimeSim_Init(uint64_t baseFileTime, uint64_t realStartFileTime)
{
    g_baseFt = baseFileTime;
    g_realStartFt = realStartFileTime;
}

uint64_t TimeSim_Now()
{
    if (!g_timeReady) return RealNow();
    uint64_t real = RealNow();
    return g_baseFt + (real - g_realStartFt);
}

static void FillFileTime(FILETIME* out)
{
    uint64_t now = TimeSim_Now();
    out->dwLowDateTime = (DWORD)(now & 0xFFFFFFFFu);
    out->dwHighDateTime = (DWORD)(now >> 32);
}

static void WINAPI DetourGetSystemTimeAsFileTime(LPFILETIME lp)
{
    if (lp) FillFileTime(lp);
}

static void WINAPI DetourGetSystemTimePreciseAsFileTime(LPFILETIME lp)
{
    if (lp) FillFileTime(lp);
}

static void WINAPI DetourGetSystemTime(LPSYSTEMTIME st)
{
    if (!st) return;
    FILETIME ft;
    FillFileTime(&ft);
    FileTimeToSystemTime(&ft, st);
}

static void WINAPI DetourGetLocalTime(LPSYSTEMTIME st)
{
    if (!st) return;
    FILETIME ft, lft;
    FillFileTime(&ft);
    if (FileTimeToLocalFileTime(&ft, &lft)) FileTimeToSystemTime(&lft, st);
    else FileTimeToSystemTime(&ft, st);
}

static LONG NTAPI DetourNtQuerySystemTime(PLARGE_INTEGER t)
{
    if (t) t->QuadPart = (LONGLONG)TimeSim_Now();
    return 0; // STATUS_SUCCESS
}

struct PendingHook
{
    LPVOID target;
    LPVOID orig;
};

static PendingHook g_hooks[24];
static int g_hookCount = 0;

// Resolves the export, de-duplicates forwarded addresses and creates the hook.
// Returns false if the export is missing or the hook cannot be created.
static bool AddHook(HMODULE mod, const char* name, LPVOID detour, LPVOID* origOut)
{
    if (!mod) return false;
    FARPROC p = GetProcAddress(mod, name);
    if (!p) return false;
    for (int i = 0; i < g_hookCount; i++)
    {
        if (g_hooks[i].target == (LPVOID)p)
        {
            if (origOut) *origOut = g_hooks[i].orig;
            return true;
        }
    }
    if (g_hookCount >= 24) return false;
    LPVOID orig = nullptr;
    if (MH_CreateHook((LPVOID)p, detour, &orig) != MH_OK) return false;
    g_hooks[g_hookCount].target = (LPVOID)p;
    g_hooks[g_hookCount].orig = orig;
    g_hookCount++;
    if (origOut) *origOut = orig;
    return true;
}

bool TimeSim_InstallHooks()
{
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    HMODULE kbase = GetModuleHandleW(L"kernelbase.dll");
    if (!ntdll || !k32) return false;

    // Real-time source first, so the detours below can compute the simulated time.
    LPVOID origNt = nullptr;
    if (!AddHook(ntdll, "NtQuerySystemTime", (LPVOID)DetourNtQuerySystemTime, &origNt)) return false;
    g_realNtQuerySystemTime = (NtQuerySystemTime_t)origNt;
    g_timeReady = true;

    // Required wall-clock hooks.
    if (!AddHook(k32, "GetSystemTimeAsFileTime", (LPVOID)DetourGetSystemTimeAsFileTime, nullptr)) return false;
    if (!AddHook(k32, "GetSystemTime", (LPVOID)DetourGetSystemTime, nullptr)) return false;
    if (!AddHook(k32, "GetLocalTime", (LPVOID)DetourGetLocalTime, nullptr)) return false;

    // Optional hooks: present on modern Windows only, or aliases of the kernel32 exports.
    AddHook(kbase, "GetSystemTimeAsFileTime", (LPVOID)DetourGetSystemTimeAsFileTime, nullptr);
    AddHook(k32, "GetSystemTimePreciseAsFileTime", (LPVOID)DetourGetSystemTimePreciseAsFileTime, nullptr);
    AddHook(kbase, "GetSystemTimePreciseAsFileTime", (LPVOID)DetourGetSystemTimePreciseAsFileTime, nullptr);

    for (int i = 0; i < g_hookCount; i++)
    {
        if (MH_EnableHook(g_hooks[i].target) != MH_OK) return false;
    }
    return true;
}
