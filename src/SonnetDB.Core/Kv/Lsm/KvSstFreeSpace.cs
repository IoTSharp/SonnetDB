using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SonnetDB.Kv.Lsm;

/// <summary>按 SST 实际目录查询调用方可用字节，兼容目录挂载的卷、网络共享和用户配额。</summary>
internal static class KvSstFreeSpace
{
    internal static long GetAvailableBytes(string directory)
    {
        string path = Path.GetFullPath(directory);
        if (!OperatingSystem.IsWindows())
            return new DriveInfo(path).AvailableFreeSpace;

        // Windows 的 DriveInfo 会归一化到驱动器根目录。直接传目录以解析嵌套卷，UNC 需要末尾分隔符。
        if (!Path.EndsInDirectorySeparator(path))
            path += Path.DirectorySeparatorChar;
        if (GetDiskFreeSpaceExW(path, out ulong available, out _, out _) == 0)
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException($"无法查询 SST 目录 '{path}' 的可用空间。", new Win32Exception(error));
        }
        return available > long.MaxValue ? long.MaxValue : (long)available;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetDiskFreeSpaceExW(string directory, out ulong availableToCaller,
        out ulong totalBytes, out ulong totalFreeBytes);
}
