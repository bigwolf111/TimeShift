using System.Runtime.InteropServices;

namespace TimeShift.Core
{
    /// <summary>
    /// Shared-memory layout handed to the injected hook DLL (TimeShiftHook32/64.dll).
    /// Must stay binary-compatible with src/TimeShift.Hook/src/HookConfig.h (size 1216 bytes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    public struct HookConfig
    {
        public const uint MagicValue = 0x4B534854; // 'TSHK'
        public const uint CurrentVersion = 1;
        public const uint FlagTrackFiles = 0x1;

        public uint Magic;
        public uint Version;
        public ulong BaseFileTime;       // simulated clock start, UTC FILETIME
        public ulong RealStartFileTime;  // real UTC FILETIME at launch
        public uint Flags;
        public uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string PipeName;          // full pipe path: \\.\pipe\TimeShift_xxx
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string ExtFilter;         // "*" or ".txt;.log"
    }
}
