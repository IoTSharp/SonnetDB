using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SonnetDB.Storage;

/// <summary>
/// 对已打开的本地只读文件取身份。只供封口文件的可丢弃缓存使用，不以路径或 mtime 单独判定命中。
/// </summary>
internal static class ImmutableFileIdentity
{
    /// <summary>从实际读取的句柄提取长度、设备、对象编号、内容和元数据变更时间。身份不完整时禁用缓存。</summary>
    internal static bool TryGetFingerprint(SafeFileHandle handle, Span<byte> destination)
    {
        if (destination.Length != SHA256.HashSizeInBytes || handle.IsInvalid || handle.IsClosed)
            return false;

        Span<long> fields = stackalloc long[8];
        try
        {
            if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                // Linux x86-64 的 fstat 兼容没有 statx 的旧内核。挂载编号会随容器变化，不能参与身份。
                if (ReadLinuxStat(handle, out var stat) != 0 || (stat.Mode & 0xF000) != 0x8000
                    || stat.Inode == 0 || stat.Size < 0 || stat.ChangeNs is <= 0 or >= 1_000_000_000
                    || stat.ModificationNs is < 0 or >= 1_000_000_000
                    || stat.ChangeSeconds <= 0 || stat.ChangeSeconds >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1)
                    return false;

                fields[0] = 1;
                fields[1] = stat.Device;
                fields[2] = stat.Inode;
                fields[3] = stat.Size;
                fields[4] = stat.ModificationSeconds;
                fields[5] = stat.ModificationNs;
                fields[6] = stat.ChangeSeconds;
                fields[7] = stat.ChangeNs;
            }
            else if (OperatingSystem.IsWindows())
            {
                if (!ReadFileBasicInfo(handle, 0, out var basic, 40)
                    || !ReadFileIdInfo(handle, 18, out var id, 24)
                    || (id.Low == 0 && id.High == 0) || basic.ChangeTime <= 0
                    || basic.ChangeTime % TimeSpan.TicksPerSecond == 0)
                    return false;

                fields[0] = 2;
                fields[1] = id.VolumeSerial;
                fields[2] = id.Low;
                fields[3] = id.High;
                fields[4] = RandomAccess.GetLength(handle);
                fields[5] = basic.CreationTime;
                fields[6] = basic.LastWriteTime;
                fields[7] = basic.ChangeTime;
            }
            else
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException
            or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            // 仅禁用派生缓存。源文件仍将通过原来的读路径完整校验。
            return false;
        }

        SHA256.HashData(MemoryMarshal.AsBytes(fields), destination);
        return true;
    }

    private static int ReadLinuxStat(SafeFileHandle handle, out LinuxStat result)
    {
        try
        {
            return Fstat(handle, out result);
        }
        catch (EntryPointNotFoundException)
        {
            // glibc 2.33 之前的 x86-64 导出 __fxstat，_STAT_VER 为 1。
            return Fxstat(1, handle, out result);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 144)]
    private struct LinuxStat
    {
        public long Device;
        public long Inode;
        public long Links;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public uint Padding;
        public long Rdev;
        public long Size;
        public long BlockSize;
        public long Blocks;
        public long AccessSeconds;
        public long AccessNs;
        public long ModificationSeconds;
        public long ModificationNs;
        public long ChangeSeconds;
        public long ChangeNs;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 40)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FileIdInfo
    {
        public long VolumeSerial;
        public long Low;
        public long High;
    }

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int Fstat(SafeFileHandle handle, out LinuxStat result);

    [DllImport("libc", EntryPoint = "__fxstat")]
    private static extern int Fxstat(int version, SafeFileHandle handle, out LinuxStat result);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFileBasicInfo(SafeFileHandle handle, int kind, out FileBasicInfo result, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFileIdInfo(SafeFileHandle handle, int kind, out FileIdInfo result, uint size);
}
