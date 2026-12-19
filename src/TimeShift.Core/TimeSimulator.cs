using System;

namespace TimeShift.Core
{
    /// <summary>
    /// Simulated clock shared by the GUI and the injected hook DLL.
    /// simulatedUtc = BaseUtc + (realUtc - RealStartUtc), i.e. the clock starts at the
    /// chosen time and advances at 1:1 real speed (never frozen).
    /// </summary>
    public sealed class TimeSimulator
    {
        public DateTime BaseLocalTime { get; }
        public DateTime BaseUtcTime { get; }
        public long BaseFileTime { get; }
        public long RealStartFileTime { get; }

        public TimeSimulator(DateTime baseLocalTime)
        {
            // The picker gives a wall time without zone info; interpret it as local time.
            BaseLocalTime = DateTime.SpecifyKind(baseLocalTime, DateTimeKind.Unspecified);
            BaseUtcTime = TimeZoneInfo.ConvertTimeToUtc(BaseLocalTime);
            BaseFileTime = BaseUtcTime.ToFileTimeUtc();
            RealStartFileTime = GetRealFileTime();
        }

        /// <summary>Real wall clock as UTC FILETIME (100 ns units).</summary>
        public static long GetRealFileTime()
        {
            long ft;
            NativeMethods.GetSystemTimePreciseAsFileTime(out ft);
            return ft;
        }

        public long GetSimulatedFileTime()
        {
            long real = GetRealFileTime();
            return BaseFileTime + (real - RealStartFileTime);
        }

        public DateTime GetSimulatedUtcNow()
        {
            return DateTime.FromFileTimeUtc(GetSimulatedFileTime());
        }

        public DateTime GetSimulatedLocalNow()
        {
            return DateTime.FromFileTimeUtc(GetSimulatedFileTime()).ToLocalTime();
        }
    }
}
