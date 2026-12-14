using System.Diagnostics;
using System.Security.Cryptography;
using SonnetDB.Wal;

namespace SonnetDB.Engine;

/// <summary>将已过期的批次身份合并到按 UUID 摘要分桶的文件。调用方串行化同一桶的修改。</summary>
internal static class MeasurementReceiptArchive
{
    // SDBX1\n + 1..4096 条按 Guid.CompareTo 严格递增的记录 + 前面全部字节的 SHA-256。
    // 每条记录为 Guid.ToByteArray() 的 16 字节、目标 SHA-256 和请求 SHA-256 的原始字节。
    private static ReadOnlySpan<byte> Header => "SDBX1\n"u8;
    private const int DigestSize = 32;
    private const int RecordSize = 16 + 2 * DigestSize;
    private const int MaxRecords = 4096;

    internal static string PathFor(string root, Guid id)
    {
        string key = Bucket(id);
        return Path.Combine(root, MeasurementReceipt.DirectoryName, key[..2], key + ".expired");
    }

    internal static MeasurementReceipt? Find(string root, Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathFor(root, id);
        byte[]? bytes = Read(path);
        if (bytes is null)
            return null;

        return Inspect(bytes, Bucket(id), id, out _, cancellationToken);
    }

    internal static int Validate(string path, string normalizedRelativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = Path.GetFileNameWithoutExtension(normalizedRelativePath);
        if (key.Length != 4 || normalizedRelativePath != $"{MeasurementReceipt.DirectoryName}/{key[..2]}/{key}.expired")
            throw new InvalidDataException("过期批次归档路径无效。");

        byte[] bytes = Read(path) ?? throw new InvalidDataException("过期批次归档缺失。");
        Inspect(bytes, key, Guid.Empty, out _, cancellationToken);
        return (bytes.Length - Header.Length - DigestSize) / RecordSize;
    }

    internal static long Add(string root, MeasurementReceipt receipt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (receipt.BatchId == Guid.Empty || !ValidHash(receipt.TargetHash) || !ValidHash(receipt.PayloadSha256))
            throw new InvalidDataException("待归档的批次标识或摘要无效。");
        if (receipt.States.Contains(MeasurementReceipt.Unknown))
            throw new InvalidDataException("包含未知结果的回执禁止归档。");

        string path = PathFor(root, receipt.BatchId);
        byte[]? previous = Read(path);
        int offset = Header.Length;
        if (previous is not null)
        {
            var existing = Inspect(previous, Bucket(receipt.BatchId), receipt.BatchId, out offset, cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(existing.TargetHash, receipt.TargetHash, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existing.PayloadSha256, receipt.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("过期批次身份冲突，禁止覆盖。");

                // 上一次发布可能在改名成功后刷新目录失败。只有重试同步完成，才能删除原回执。
                DirectoryFsync.FlushRequired(Path.GetDirectoryName(path)!);
                return 0;
            }
            if (previous.Length == Header.Length + MaxRecords * RecordSize + DigestSize)
                throw new IOException("过期批次归档分桶已满，保留原回执。");
        }

        int oldSize = previous?.Length ?? 0;
        byte[] next = new byte[(previous?.Length ?? Header.Length + DigestSize) + RecordSize];
        if (previous is null)
            Header.CopyTo(next);
        else
        {
            previous.AsSpan(0, offset).CopyTo(next);
            previous.AsSpan(offset, oldSize - DigestSize - offset).CopyTo(next.AsSpan(offset + RecordSize));
        }

        receipt.BatchId.TryWriteBytes(next.AsSpan(offset, 16));
        Convert.FromHexString(receipt.TargetHash).CopyTo(next, offset + 16);
        Convert.FromHexString(receipt.PayloadSha256).CopyTo(next, offset + 16 + DigestSize);
        SHA256.HashData(next.AsSpan(0, next.Length - DigestSize), next.AsSpan(next.Length - DigestSize));
        Publish(path, next, previous is not null, cancellationToken);
        return next.Length - oldSize;
    }

    private static bool ValidHash(string digest) => digest.Length == 64 && digest.All(char.IsAsciiHexDigit);

    private static string Bucket(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        Span<byte> hash = stackalloc byte[DigestSize];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash[..2]);
    }

    private static byte[]? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = file.Length;
            long dataLength = length - Header.Length - DigestSize;
            if (dataLength is < RecordSize or > MaxRecords * RecordSize || dataLength % RecordSize != 0)
                throw new InvalidDataException("过期批次归档长度无效。");

            byte[] bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static MeasurementReceipt? Inspect(ReadOnlySpan<byte> bytes, string bucket, Guid id,
        out int insertionOffset, CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> data = bytes[..^DigestSize];
        Span<byte> hash = stackalloc byte[DigestSize];
        SHA256.HashData(data, hash);
        if (!data.StartsWith(Header) || !hash.SequenceEqual(bytes[^DigestSize..]))
            throw new InvalidDataException("过期批次归档版本或校验和无效。");

        // 即使命中也校验整个桶，避免未检查的后缀被重新签入新文件。
        Span<byte> idHash = stackalloc byte[DigestSize];
        long started = Stopwatch.GetTimestamp();
        Guid previous = Guid.Empty;
        insertionOffset = Header.Length;
        MeasurementReceipt? found = null;
        for (int offset = Header.Length; offset < data.Length; offset += RecordSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                throw new IOException("过期批次归档校验超时。");

            ReadOnlySpan<byte> key = data.Slice(offset, 16);
            var current = new Guid(key);
            SHA256.HashData(key, idHash);
            if (current.CompareTo(previous) <= 0 || !MatchesBucket(idHash, bucket))
                throw new InvalidDataException("过期批次标识为空、重复、无序或分桶错误。");
            previous = current;
            int order = current.CompareTo(id);
            if (order < 0)
                insertionOffset = offset + RecordSize;
            else if (order == 0)
                found = new MeasurementReceipt(id, Convert.ToHexStringLower(data.Slice(offset + 16, DigestSize)),
                    Convert.ToHexStringLower(data.Slice(offset + 16 + DigestSize, DigestSize)), string.Empty, Expired: true);
        }
        return found;
    }

    private static bool MatchesBucket(ReadOnlySpan<byte> hash, string bucket)
    {
        const string Hex = "0123456789abcdef";
        return Hex[hash[0] >> 4] == bucket[0] && Hex[hash[0] & 15] == bucket[1]
            && Hex[hash[1] >> 4] == bucket[2] && Hex[hash[1] & 15] == bucket[3];
    }

    private static void Publish(string path, byte[] bytes, bool replace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(path)!;
        if (!replace)
        {
            Directory.CreateDirectory(directory);
            string parent = Path.GetDirectoryName(directory)!;
            DirectoryFsync.FlushRequired(Path.GetDirectoryName(parent)!);
            DirectoryFsync.FlushRequired(parent);
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownsTemp = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: replace);
            ownsTemp = false;
            DirectoryFsync.FlushRequired(directory);
        }
        finally
        {
            if (ownsTemp)
                File.Delete(temp);
        }
    }
}
