using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SonnetDB.Storage;

namespace SonnetMQ;

public sealed partial class SonnetMqStore
{
    private readonly string? _recoveryDirectory;

    internal long RecoveryCacheHits { get; private set; }
    internal long RecoveryCacheMisses { get; private set; }
    internal long RecoveryCacheWrites { get; private set; }

    private static string? GetRecoveryDirectory(SonnetMqOptions options)
    {
        if (options.OpenMode != SonnetMqOpenMode.Directory || string.IsNullOrWhiteSpace(options.RecoveryCacheRoot)
            || !Path.IsPathFullyQualified(options.RecoveryCacheRoot))
            return null;
        try
        {
            var root = Path.GetFullPath(options.RecoveryCacheRoot);
            return PathsOverlap(root, options.Path) ? null : Path.Combine(root, "mq");
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 仅读取已经封口的目录段，在独立受信目录预热恢复摘要。不会获取队列写租约、修尾或执行保留策略。
    /// 即使预热成功，正式打开仍按当前文件身份和顺序逐段复核。
    /// </summary>
    /// <param name="options">现存队列和外置缓存目录，索引步长应与目标进程一致。</param>
    /// <param name="cancellationToken">在文件和记录边界响应取消。</param>
    /// <param name="progress">每完成一个候选段报告已处理数与其中可用数。</param>
    /// <returns>命中或成功生成摘要的段数。跳过并发裁剪的段和不满足缓存条件的段。</returns>
    public static int WarmRecoveryCache(SonnetMqOptions options, CancellationToken cancellationToken = default,
        Action<int, int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Path);
        cancellationToken.ThrowIfCancellationRequested();
        using var store = new SonnetMqStore(options);
        if (store._recoveryDirectory is null)
            throw new ArgumentException("请指定独立的外置恢复缓存绝对目录并使用目录队列。", nameof(options));
        using var replay = new SegmentReplayReader();
        int processed = 0, available = 0;
        const int limit = 100_000;
        int remaining = limit;
        foreach (string directory in Directory.EnumerateDirectories(store.RootDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (--remaining < 0)
                throw new InvalidDataException("SonnetMQ 预热超出目录及段数量上限。");
            if (!TryDecodeTopicDirectory(Path.GetFileName(directory), out string topic))
                continue;
            var paths = Directory.EnumerateFiles(directory, "*.smqseg").Take(remaining + 1).Order(StringComparer.Ordinal).ToArray();
            remaining -= paths.Length;
            if (remaining < 0)
                throw new InvalidDataException("SonnetMQ 预热超出目录及段数量上限。");
            var expectedTopic = Encoding.UTF8.GetBytes(topic);
            for (int index = 0; index + 1 < paths.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var source = File.Open(paths[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    replay.BeginSegment(source, expectedTopic);
                    // 摘要只记录操作，不固化之前段的状态。预热每段使用独立状态，不保留历史消息。
                    using var state = new TopicState(topic, new object());
                    if (store.ReplaySealedSegment(source, state, ParseSegmentBaseOffset(paths[index]), replay, cancellationToken))
                        available++;
                }
                catch (FileNotFoundException) when (!File.Exists(paths[index]))
                {
                    // 在线裁剪已移除当前候选段，正式恢复会重新枚举。
                }
                progress?.Invoke(++processed, available);
            }
        }
        return available;
    }

    private string SummaryPath(string topic, long baseOffset)
    {
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(topic)));
        return Path.Combine(_recoveryDirectory!, FormattableString.Invariant($"{name}-{baseOffset:D20}.smqidx"));
    }

    private void DeleteRetiredSummary(string topic, long baseOffset)
    {
        if (_recoveryDirectory is null)
            return;
        try { File.Delete(SummaryPath(topic, baseOffset)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 源段已删除，残留摘要不会参与段枚举。
        }
    }

    private bool ReplaySealedSegment(FileStream source, TopicState state, long baseOffset, SegmentReplayReader reader,
        CancellationToken cancellationToken)
    {
        string path = SummaryPath(state.Topic, baseOffset);
        Span<byte> identity = stackalloc byte[SHA256.HashSizeInBytes];
        if (!ImmutableFileIdentity.TryGetFingerprint(source.SafeFileHandle, identity))
        {
            RecoveryCacheMisses++;
            ReplayStream(source, state, baseOffset, false, reader, cancellationToken);
            return false;
        }

        byte[] prefix = RecoverySummary.Header(identity, reader.Length, state.Topic, baseOffset, _offsetIndexStride);
        byte[]? cached = RecoverySummary.TryLoad(path, prefix);
        if (cached is not null
            && ReplaySummary(cached.AsSpan(prefix.Length), state, baseOffset, reader.Length, false, cancellationToken)
            && MatchesIdentity(source, identity))
        {
            // 摘要解析和文件二次核对全部完成后才修改共享状态，防止部分 ACK 被重复应用。
            ReplaySummary(cached.AsSpan(prefix.Length), state, baseOffset, reader.Length, true, cancellationToken);
            RecoveryCacheHits++;
            return true;
        }

        RecoveryCacheMisses++;
        using var summary = new RecoverySummary(prefix, _offsetIndexStride);
        ReplayStream(source, state, baseOffset, false, reader, cancellationToken, summary);
        cancellationToken.ThrowIfCancellationRequested();
        if (!MatchesIdentity(source, identity) || !summary.TryPublish(path))
            return false;
        RecoveryCacheWrites++;
        return true;
    }

    private static bool MatchesIdentity(FileStream source, ReadOnlySpan<byte> expected)
    {
        Span<byte> current = stackalloc byte[SHA256.HashSizeInBytes];
        return ImmutableFileIdentity.TryGetFingerprint(source.SafeFileHandle, current) && current.SequenceEqual(expected);
    }

    /// <summary>每一连续消息范围都在同一步长内，不包含中途的组事件、消息 ID 或新的稀疏锚点。</summary>
    private bool ReplaySummary(ReadOnlySpan<byte> data, TopicState state, long baseOffset, long length,
        bool apply, CancellationToken cancellationToken)
    {
        long trimmed = state.TrimmedBeforeOffset;
        long records = 0;
        int entries = 0;
        while (!data.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entries > RecoverySummary.MaxEntries || data.Length < 9)
                return false;
            byte type = data[0];
            long offset = BinaryPrimitives.ReadInt64LittleEndian(data[1..]);
            if (offset < 0)
                return false;
            data = data[9..];
            if (type == RecordTypeMessage)
            {
                if (data.Length < 20)
                    return false;
                long position = BinaryPrimitives.ReadInt64LittleEndian(data);
                long last = BinaryPrimitives.ReadInt64LittleEndian(data[8..]);
                int idLength = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
                data = data[20..];
                if (position < 0 || position > length - HeaderSize || last < offset || last == long.MaxValue
                    || last / _offsetIndexStride != offset / _offsetIndexStride
                    || (offset < trimmed && last >= trimmed) || idLength is < 0 or > MaxMessageIdBytes
                    || idLength > data.Length || (idLength != 0 && last != offset))
                    return false;
                records += last - offset + 1;
                if (apply)
                {
                    string? id = idLength > 0 && _options.MessageIdDeduplicationWindow > 0
                        ? Encoding.UTF8.GetString(data[..idLength]) : null;
                    var location = new RecordLocation(baseOffset, position);
                    state.ReplayColdMessage(offset, location, _offsetIndexStride, _options.MessageIdDeduplicationWindow, id);
                    if (last != offset)
                        state.ReplayColdMessage(last, location, _offsetIndexStride, _options.MessageIdDeduplicationWindow, null);
                }
                data = data[idLength..];
            }
            else
            {
                if (type is < RecordTypeAck or > RecordTypeReliableAck || data.Length < 8)
                    return false;
                int meta = BinaryPrimitives.ReadInt32LittleEndian(data);
                int payload = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
                data = data[8..];
                if (meta is < 0 or > MaxHeadersBytes || payload is < 0 or > MaxPayloadBytes || meta + payload > data.Length
                    || (type == RecordTypeOffsetReset && meta < 1 + sizeof(long))
                    || (type == RecordTypeReliableAck && (meta < 2 || meta > MaxNameBytes + 1
                        || data[0] != ReliableMetaTag || payload != SHA256.HashSizeInBytes)))
                    return false;
                if (type == RecordTypeTombstone)
                    trimmed = Math.Max(trimmed, offset);
                if (apply)
                    ApplyControl(state, type, offset, data[..meta], data.Slice(meta, payload));
                data = data[(meta + payload)..];
                records++;
            }
        }
        return records <= length / HeaderSize && (length == 0 || records > 0);
    }

    /// <summary>可丢弃的本地小端二进制格式。控制事件逐项保留，无 ID 的普通消息按锚点边界压缩。</summary>
    private sealed class RecoverySummary(byte[] prefix, int stride) : IDisposable
    {
        internal const int MaxEntries = 65536;
        private const int MaxBytes = 4 * 1024 * 1024;
        private readonly MemoryStream _buffer = new();
        private int _entries;
        private long _last = -1;
        private bool _disabled;

        internal static byte[] Header(ReadOnlySpan<byte> identity, long length, string topic, long baseOffset, int stride)
        {
            byte[] bytes = new byte[92];
            "SMQIDX01"u8.CopyTo(bytes);
            identity.CopyTo(bytes.AsSpan(8));
            SHA256.HashData(Encoding.UTF8.GetBytes(topic), bytes.AsSpan(40, 32));
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(72), baseOffset);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(80), length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(88), stride);
            return bytes;
        }

        private bool Reserve(int bytes)
        {
            if (++_entries > MaxEntries || _buffer.Length + bytes + prefix.Length + SHA256.HashSizeInBytes > MaxBytes)
            {
                _disabled = true;
                return false;
            }
            return true;
        }

        internal void AppendMessage(long offset, long position, string? messageId)
        {
            if (_disabled)
                return;
            if (messageId is null && _last >= 0 && offset == _last + 1 && offset % stride != 0)
            {
                // 无 ID 消息范围的最后 12 字节是结束位点和零长度 ID。
                BinaryPrimitives.WriteInt64LittleEndian(_buffer.GetBuffer().AsSpan((int)_buffer.Length - 12), offset);
                _last = offset;
                return;
            }

            byte[] id = messageId is null ? [] : Encoding.UTF8.GetBytes(messageId);
            if (!Reserve(29 + id.Length))
                return;
            Span<byte> entry = stackalloc byte[29];
            entry[0] = RecordTypeMessage;
            BinaryPrimitives.WriteInt64LittleEndian(entry[1..], offset);
            BinaryPrimitives.WriteInt64LittleEndian(entry[9..], position);
            BinaryPrimitives.WriteInt64LittleEndian(entry[17..], offset);
            BinaryPrimitives.WriteInt32LittleEndian(entry[25..], id.Length);
            _buffer.Write(entry);
            _buffer.Write(id);
            _last = messageId is null ? offset : -1;
        }

        internal void AppendControl(byte type, long offset, ReadOnlySpan<byte> meta, ReadOnlySpan<byte> payload)
        {
            if (_disabled || !Reserve(17 + meta.Length + payload.Length))
                return;
            _last = -1;
            Span<byte> entry = stackalloc byte[17];
            entry[0] = type;
            BinaryPrimitives.WriteInt64LittleEndian(entry[1..], offset);
            BinaryPrimitives.WriteInt32LittleEndian(entry[9..], meta.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[13..], payload.Length);
            _buffer.Write(entry);
            _buffer.Write(meta);
            _buffer.Write(payload);
        }

        internal static byte[]? TryLoad(string path, ReadOnlySpan<byte> expected)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                long length = file.Length;
                if (length > MaxBytes || length < expected.Length + SHA256.HashSizeInBytes)
                    return null;
                byte[] data = new byte[(int)length - SHA256.HashSizeInBytes];
                file.ReadExactly(data);
                Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                file.ReadExactly(hash);
                return data.AsSpan().StartsWith(expected) && hash.SequenceEqual(SHA256.HashData(data)) ? data : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal bool TryPublish(string path)
        {
            if (_disabled)
                return false;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsTemporary = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemporary = true;
                    var body = _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    hash.AppendData(prefix);
                    hash.AppendData(body);
                    output.Write(prefix);
                    output.Write(body);
                    output.Write(hash.GetHashAndReset());
                }
                File.Move(temporary, path, overwrite: true);
                ownsTemporary = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                if (ownsTemporary)
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        public void Dispose() => _buffer.Dispose();
    }
}
