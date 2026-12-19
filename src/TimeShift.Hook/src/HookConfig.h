#pragma once
#include <stdint.h>

// Shared-memory layout handed over by the GUI (TimeShift.Core.HookConfig).
// The layout must be identical for x86 and x64 builds: fixed-width types, pack(8).
#define TIMESHIFT_CFG_MAGIC 0x4B534854u // 'TSHK'
#define TIMESHIFT_CFG_VERSION 1u
#define TIMESHIFT_FLAG_TRACK_FILES 0x1u
#define TIMESHIFT_PIPE_MAX 80
#define TIMESHIFT_EXTFILTER_MAX 512

#pragma pack(push, 8)
struct TimeShiftHookConfig
{
    uint32_t magic;
    uint32_t version;
    uint64_t baseFileTime;      // simulated clock start (UTC FILETIME)
    uint64_t realStartFileTime; // real UTC FILETIME at launch
    uint32_t flags;             // bit 0: track file creations
    uint32_t reserved;
    wchar_t pipeName[TIMESHIFT_PIPE_MAX];
    wchar_t extFilter[TIMESHIFT_EXTFILTER_MAX];
};
#pragma pack(pop)

static_assert(sizeof(TimeShiftHookConfig) == 1216, "TimeShiftHookConfig size must match the C# side");
