using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TimeShift.Core
{
    public sealed class FileTimes
    {
        public long CreationFileTime;
        public long LastAccessFileTime;
        public long LastWriteFileTime;
        public long ChangeFileTime;

        public override string ToString()
        {
            return string.Format("创建={0:yyyy-MM-dd HH:mm:ss.fff} 修改={1:yyyy-MM-dd HH:mm:ss.fff} 访问={2:yyyy-MM-dd HH:mm:ss.fff} 变更={3:yyyy-MM-dd HH:mm:ss.fff}",
                ToLocal(CreationFileTime), ToLocal(LastWriteFileTime), ToLocal(LastAccessFileTime), ToLocal(ChangeFileTime));
        }

        private static DateTime ToLocal(long ft)
        {
            if (ft <= 0) return DateTime.MinValue;
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch { return DateTime.MinValue; }
        }
    }

    /// <summary>
    /// Reads and writes the four NTFS timestamps (Creation, LastWrite, LastAccess, Change)
    /// through NtQueryInformationFile / NtSetInformationFile with FileBasicInformation.
    /// The "Change" time is not reachable with the .NET File API, so NT APIs are used.
    /// </summary>
    public static class FileTimeWriter
    {
        private const int StatusSharingViolation = unchecked((int)0xC0000043);

        /// <summary>Returns true when the NTSTATUS is a success code.</summary>
        public static bool IsSuccess(int status) => status >= 0;

        /// <summary>Reads all four NTFS timestamps of a file. Throws on failure.</summary>
        public static FileTimes Read(string path)
        {
            IntPtr h = NativeMethods.CreateFileW(path, NativeMethods.FILE_READ_ATTRIBUTES, NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero, NativeMethods.OPEN_EXISTING, NativeMethods.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (h == NativeMethods.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException(string.Format("打开文件失败 (Win32 错误 {0}): {1}", err, path));
            }
            try
            {
                NativeMethods.IO_STATUS_BLOCK iosb;
                NativeMethods.FILE_BASIC_INFORMATION info;
                int status = NativeMethods.NtQueryInformationFile(h, out iosb, out info,
                    Marshal.SizeOf(typeof(NativeMethods.FILE_BASIC_INFORMATION)), NativeMethods.FileBasicInformationClass);
                if (!IsSuccess(status))
                {
                    throw new IOException(string.Format("NtQueryInformationFile 失败 (0x{0:X8}): {1}", status, path));
                }
                return new FileTimes
                {
                    CreationFileTime = info.CreationTime,
                    LastAccessFileTime = info.LastAccessTime,
                    LastWriteFileTime = info.LastWriteTime,
                    ChangeFileTime = info.ChangeTime
                };
            }
            finally
            {
                NativeMethods.CloseHandle(h);
            }
        }

        /// <summary>
        /// Sets Creation, LastAccess, LastWrite and Change time of a file to the given UTC FILETIME.
        /// Returns the final NTSTATUS (>= 0 means success). Retries briefly on sharing violations.
        /// </summary>
        public static int SetAllTimes(string path, long fileTimeUtc)
        {
            int status = unchecked((int)0x80004005);
            for (int attempt = 0; attempt < 25; attempt++)
            {
                IntPtr h = NativeMethods.CreateFileW(path, NativeMethods.FILE_WRITE_ATTRIBUTES, NativeMethods.FILE_SHARE_ALL,
                    IntPtr.Zero, NativeMethods.OPEN_EXISTING, NativeMethods.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
                if (h == NativeMethods.INVALID_HANDLE_VALUE)
                {
                    int err = Marshal.GetLastWin32Error();
                    status = unchecked((int)(0x80070000u | (uint)err));
                    if (err == 32 || err == 5 || err == 33)
                    {
                        Thread.Sleep(50);
                        continue;
                    }
                    return status;
                }
                try
                {
                    var info = new NativeMethods.FILE_BASIC_INFORMATION
                    {
                        CreationTime = fileTimeUtc,
                        LastAccessTime = fileTimeUtc,
                        LastWriteTime = fileTimeUtc,
                        ChangeTime = fileTimeUtc,
                        FileAttributes = 0 // 0 = keep attributes unchanged
                    };
                    NativeMethods.IO_STATUS_BLOCK iosb;
                    status = NativeMethods.NtSetInformationFile(h, out iosb, ref info,
                        Marshal.SizeOf(typeof(NativeMethods.FILE_BASIC_INFORMATION)), NativeMethods.FileBasicInformationClass);
                }
                finally
                {
                    NativeMethods.CloseHandle(h);
                }
                if (status == StatusSharingViolation)
                {
                    Thread.Sleep(50);
                    continue;
                }
                return status;
            }
            return status;
        }
    }
}
