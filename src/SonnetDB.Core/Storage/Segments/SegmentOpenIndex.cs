using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SonnetDB.Storage.Format;

namespace SonnetDB.Storage.Segments;

/// <summary>
/// 派生索引只保存原始块头和字段名，顺序与段尾索引相同。命中时仍走 SegmentReader 的全部描述符验证。
/// </summary>
internal sealed class SegmentOpenIndex
{
    private const int BufferSize = 256 * 1024;
    private const int MaxFieldBytes = 64 * 1024;
    private static ReadOnlySpan<byte> Magic => "SDBHDX01"u8;

    private readonly string _path;
    private readonly SafeFileHandle _handle;
    private readonly byte[] _identity;
    private readonly byte[] _key;

    private SegmentOpenIndex(string root, SafeFileHandle handle, byte[] identity, byte[] key)
    {
        _path = Path.Combine(root, "segments", Convert.ToHexString(key) + ".sdbhdx");
        _handle = handle;
        _identity = identity;
        _key = key;
    }

    /// <summary>只接受与目标数据目录分离的外置绝对路径。</summary>
    internal static string? ResolveRoot(string? cacheRoot, string database)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot) || !Path.IsPathFullyQualified(cacheRoot))
            return null;
        try
        {
            string cache = Path.GetFullPath(cacheRoot);
            string data = Path.GetFullPath(database);
            return Contains(data, cache) || Contains(cache, data) ? null : cache;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }

        static bool Contains(string parent, string child)
        {
            string relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    /// <summary>只有完整验证段头、段尾、索引且能取得可靠文件身份的映射段才可复用派生索引。</summary>
    internal static SegmentOpenIndex? TryCreate(SegmentReaderOptions options, SegmentByteSource source,
        SegmentHeader header, SegmentFooter footer, ReadOnlySpan<byte> index)
    {
        if (!options.VerifyIndexCrc || !options.VerifyBlockCrc || footer.IndexCount <= 0
            || source is not MemoryMappedSegmentByteSource mapped
            || string.IsNullOrWhiteSpace(options.RecoveryCacheRoot)
            || !Path.IsPathFullyQualified(options.RecoveryCacheRoot))
            return null;

        var identity = new byte[SHA256.HashSizeInBytes];
        if (!ImmutableFileIdentity.TryGetFingerprint(mapped.Handle, identity))
            return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Magic);
        hash.AppendData(identity);
        hash.AppendData(MemoryMarshal.AsBytes(new ReadOnlySpan<SegmentHeader>(in header)));
        hash.AppendData(MemoryMarshal.AsBytes(new ReadOnlySpan<SegmentFooter>(in footer)));
        hash.AppendData(index);
        return new SegmentOpenIndex(options.RecoveryCacheRoot, mapped.Handle, identity, hash.GetHashAndReset());
    }

    private bool MatchesSource()
    {
        Span<byte> identity = stackalloc byte[SHA256.HashSizeInBytes];
        return ImmutableFileIdentity.TryGetFingerprint(_handle, identity) && identity.SequenceEqual(_identity);
    }

    internal static bool IsCacheError(Exception error)
        => error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;

    /// <summary>从缓存读取时仅允许有限大小的元数据，所有字段验证通过并核对摘要和源身份后才能使用。</summary>
    internal sealed class Reader : IDisposable
    {
        private readonly FileStream _stream;
        private readonly SegmentOpenIndex _index;
        private readonly IncrementalHash _hash;
        private readonly byte[] _scratch = new byte[MaxFieldBytes];

        internal Reader(SegmentOpenIndex index)
        {
            _index = index;
            _stream = new FileStream(index._path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                BufferSize, FileOptions.SequentialScan);
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                if (!Read(Magic.Length).SequenceEqual(Magic)
                    || !Read(index._key.Length).SequenceEqual(index._key))
                    throw new InvalidDataException("段派生索引版本或来源不匹配。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal ReadOnlySpan<byte> Read(int length)
        {
            if ((uint)length > MaxFieldBytes)
                throw new InvalidDataException("段派生索引字段过长。");
            var bytes = _scratch.AsSpan(0, length);
            _stream.ReadExactly(bytes);
            _hash.AppendData(bytes);
            return bytes;
        }

        internal bool Verify()
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            _stream.ReadExactly(digest);
            return _stream.ReadByte() == -1 && digest.SequenceEqual(_hash.GetHashAndReset()) && _index.MatchesSource();
        }

        public void Dispose()
        {
            _hash.Dispose();
            _stream.Dispose();
        }
    }

    /// <summary>边解析原段边收集元数据。目录只读、空间不足或字段超限时保留原段校验结果，放弃缓存。</summary>
    internal sealed class Writer : IDisposable
    {
        private readonly SegmentOpenIndex _index;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private FileStream? _stream;
        private string? _temporaryPath;

        internal Writer(SegmentOpenIndex index)
        {
            _index = index;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(index._path)!);
                string temp = index._path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                _stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize);
                _temporaryPath = temp;
                Append(Magic);
                Append(index._key);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                Dispose();
            }
        }

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            if (_stream == null)
                return;
            if (bytes.Length > MaxFieldBytes)
            {
                Dispose();
                return;
            }
            try
            {
                _stream.Write(bytes);
                _hash.AppendData(bytes);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                Dispose();
            }
        }

        internal bool Publish()
        {
            if (_stream == null || !_index.MatchesSource())
                return false;
            try
            {
                _stream.Write(_hash.GetHashAndReset());
                _stream.Dispose();
                _stream = null;
                File.Move(_temporaryPath!, _index._path, overwrite: true);
                _temporaryPath = null;
                return true;
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                return false;
            }
        }

        public void Dispose()
        {
            _hash.Dispose();
            try
            {
                _stream?.Dispose();
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // 缓存写入失败只影响下次启动速度，不遮蔽原始段的错误。
            }
            _stream = null;
            if (_temporaryPath == null)
                return;
            try
            {
                File.Delete(_temporaryPath);
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                // 残余临时文件不符合 .sdbhdx 名称，下次启动不会读取。
            }
            _temporaryPath = null;
        }
    }
}
