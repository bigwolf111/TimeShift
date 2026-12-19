#pragma once
struct TimeShiftHookConfig;

// Installs NtCreateFile / NtClose hooks when the config enables file tracking.
bool FileTracker_Install(const TimeShiftHookConfig* cfg);
