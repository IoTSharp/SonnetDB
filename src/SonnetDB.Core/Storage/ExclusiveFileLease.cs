namespace SonnetDB.Storage;

/// <summary>
/// 以运行时统一的独占文件共享合同取得生命周期租约。
/// </summary>
/// <remarks>
/// <see cref="FileShare.None"/> 是这里唯一的锁原语。Windows 使用句柄共享拒绝，Unix 由运行时使用
/// 文件锁。不要在同一个句柄上追加 <see cref="FileStream.Lock(long, long)"/>，否则会把不同的锁机制
/// 叠加到同一文件，在 Linux NFSv3 上可能把本进程误判为另一个 owner。
/// </remarks>
internal static class ExclusiveFileLease
{
    private const int BufferSize = 1;

    internal static FileStream OpenOrCreate(string path)
        => Open(path, FileMode.OpenOrCreate);

    internal static FileStream OpenExisting(string path)
        => Open(path, FileMode.Open);

    private static FileStream Open(string path, FileMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, BufferSize, FileOptions.None);
    }
}
