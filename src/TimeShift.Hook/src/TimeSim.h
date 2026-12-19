#pragma once
#include <stdint.h>

// Simulated clock: simulated = base + (real - realStart), real time read through an
// unhooked trampoline of NtQuerySystemTime so the hook code never recurses.
void TimeSim_Init(uint64_t baseFileTime, uint64_t realStartFileTime);
bool TimeSim_InstallHooks();
uint64_t TimeSim_Now();
