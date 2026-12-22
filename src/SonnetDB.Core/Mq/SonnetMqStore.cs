using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SonnetMQ;

/// <summary>
/// 零依赖、本地 append-only 消息队列。
/// </summary>
public sealed partial class SonnetMqStore : IDisposable
{
    private const uint Magic = 0x514D_4E53; // SNMQ little-endian
    private const ushort Version = 2;
    private const ushort LegacyVersion = 1;
    private const byte RecordTypeMessage = 1;
    private const byte RecordTypeAck = 2;
    private const byte RecordTypeTombstone = 3;
    private const byte RecordTypeNack = 4;
    private const byte RecordTypeOffsetReset = 5;
    // v2 日志头不变。只有显式启用可靠组后才使用此控制记录，旧引擎遇未知类型拒绝打开。
    private const byte RecordTypeReliableAck = 6;
    private const int HeaderSize = 36;
    private const int MaxNameBytes = 512;
    private const int MaxHeadersBytes = 64 * 1024;
    private const int MaxPayloadBytes = 128 * 1024 * 1024;
    private const int MaxMessageIdBytes = 256;
    private const string MessageIdHeader = "message-id";
    private const int SegmentFileNameWidth = 20;

    private readonly object _globalSync = new();
    private readonly ReaderWriterLockSlim _snapshotGate = new(LockRecursionPolicy.SupportsRecursion);
    private readonly SonnetMqOptions _options;
    private readonly ConcurrentDictionary<string, TopicState> _topics = new(StringComparer.Ordinal);
    private readonly object? _singleFileLock;
    private readonly int _offsetIndexStride;
    private readonly long _residentHotTailMaxBytes;
    private readonly SegmentHandleCache _handleCache;
    private Thread? _retentionWorker;
    private CancellationTokenSource? _retentionCts;
    private FileStream? _singleFileStream;
    private long _coldPayloadBytesRead;
    private long _coldPayloadBytesSkipped;
    private bool _disposed;

    private SonnetMqStore(SonnetMqOptions options)
    {
        _options = options;
        _recoveryDirectory = GetRecoveryDirectory(options);
        _offsetIndexStride = Math.Max(1, options.OffsetIndexStride);
        // 单文件模式（共享单流、无 per-topic 段边界）保持全量常驻，热尾上限视为无穷；目录模式启用有界热尾。
        _residentHotTailMaxBytes = options.OpenMode == SonnetMqOpenMode.SingleFile
            ? long.MaxValue
            : Math.Max(1, options.HotTailMaxBytes);
        // 单文件模式下所有 topic 共享同一个 FileStream，必须串行化到同一把锁（并复用为 Dispose/Flush 的全局锁）；
        // 目录模式下每个 topic 各持一把锁（见 TopicState.SyncRoot），topic 间互不阻塞。
        _singleFileLock = options.OpenMode == SonnetMqOpenMode.SingleFile ? _globalSync : null;
        _handleCache = new SegmentHandleCache(Math.Max(1, options.SegmentCacheSize));
    }

    /// <summary>
    /// 打开或创建本地 SonnetMQ 队列。
    /// </summary>
    /// <param name="options">打开选项。</param>
    /// <returns>已加载历史记录的队列实例。</returns>
    public static SonnetMqStore Open(SonnetMqOptions options)
        => Open(options, CancellationToken.None);

    /// <summary>服务启动期间可取消历史重放。未完成时释放目录租约和已打开的文件。</summary>
    internal static SonnetMqStore Open(SonnetMqOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Path);
        if (options.SegmentMaxBytes <= HeaderSize)
            throw new ArgumentOutOfRangeException(nameof(options), "SegmentMaxBytes 必须大于单条记录头长度。");
        if (options.SegmentCacheSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "SegmentCacheSize 必须为正数。");
        if (options.MessageIdDeduplicationWindow < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MessageIdDeduplicationWindow 不能为负数。");

        cancellationToken.ThrowIfCancellationRequested();
        var store = new SonnetMqStore(options);
        try
        {
            if (options.OpenMode == SonnetMqOpenMode.SingleFile)
                store.OpenSingleFile();
            else
                store.AcquireDirectoryOwnership();

            store.Replay(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            store.ValidateReliableConsumers(cancellationToken);
            store.SeekWritableSegmentsToEnd();
            store.TrimRetention();
            store.StartRetentionWorkerIfNeeded();
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    internal long ColdPayloadBytesRead => Interlocked.Read(ref _coldPayloadBytesRead);

    internal long ReplayedSegments { get; private set; }
    internal long ReplaySegmentBytes { get; private set; }

    // 仅供测试在实际 Topic writer 关闭后注入失败，验证其余 owned 资源仍被回收。
    internal Action<string>? AfterTopicDisposeTestHook { get; set; }

    // 模拟死信已发布、原组 ACK 尚未写入时的中断。
    internal Action? BeforeDeadLetterAckTestHook { get; set; }

    /// <summary>测试专用，在冷读取得段句柄后交错执行其它主题的读取。</summary>
    internal Action<string>? AfterColdHandleAcquireTestHook { get; set; }

    internal long ColdPayloadBytesSkipped => Interlocked.Read(ref _coldPayloadBytesSkipped);

    /// <summary>
    /// 只读核对当前去重窗口中的发布身份和原始正文摘要。未命中不能证明消息从未发布。
    /// </summary>
    /// <param name="topic">原发布主题。</param>
    /// <param name="messageId">原始 message-id，最多 256 个 UTF-8 字节。</param>
    /// <param name="cancellationToken">取消读取或摘要计算。</param>
    public SonnetMqPublishReceipt GetPublishReceipt(string topic, string messageId, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (Encoding.UTF8.GetByteCount(messageId) > MaxMessageIdBytes)
            throw new ArgumentOutOfRangeException(nameof(messageId));
        cancellationToken.ThrowIfCancellationRequested();
        if (!_topics.TryGetValue(topic, out var state))
            return new(topic, messageId, null, null);

        lock (state.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotDisposed();
            if (!state.TryGetMessageId(messageId, out long offset))
                return new(topic, messageId, null, null);
            // 并发组提交可能刚写完内存索引但尚未经过调用方选择的刷新屏障。
            if (_options.FlushOnPublish || _options.SyncOnPublish)
            {
                FlushPublishBatchIfNeeded(state);
                Volatile.Write(ref state.FlushedSeq, state.AppendedSeq);
            }
            var messages = PullFromState(state, offset, 1);
            if (messages.Count != 1 || messages[0].Offset != offset
                || messages[0].Headers.GetValueOrDefault(MessageIdHeader) != messageId)
                throw new InvalidDataException("发布身份与可读消息不一致，无法确认。");
            cancellationToken.ThrowIfCancellationRequested();
            string hash = Convert.ToHexStringLower(SHA256.HashData(messages[0].Payload));
            cancellationToken.ThrowIfCancellationRequested();
            return new(topic, messageId, offset, hash);
        }
    }

    /// <summary>
    /// 获取当前队列实例的运行选项快照，供管理端点展示 retention 与段缓存参数。
    /// </summary>
    public SonnetMqOptions Options => _options;

    /// <summary>
    /// 发布一条消息。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="payload">消息体。</param>
    /// <param name="options">发布选项。</param>
    /// <returns>分配给该消息的 offset。</returns>
    public long Publish(string topic, ReadOnlySpan<byte> payload, SonnetMqPublishOptions? options = null)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "消息体超过 SonnetMQ 当前单条大小上限。");

        var headers = options?.Headers ?? EmptyHeaders.Instance;
        // 单次拷贝：span → 常驻数组，直接入 prepared，不再经 entry 二次 ToArray（MQ2）。
        var prepared = new PreparedPublish(payload.ToArray(), EncodeHeaders(headers), SnapshotHeaders(headers));
        return PublishPrepared(topic, [prepared])[0];
    }

    /// <summary>
    /// 批量发布同一 Topic 下的多条消息。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="entries">消息集合。调用方可为每条消息提供独立 headers。</param>
    /// <returns>按输入顺序返回分配后的 offset。</returns>
    public IReadOnlyList<long> PublishMany(string topic, IReadOnlyList<SonnetMqPublishEntry> entries)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return [];

        var prepared = new PreparedPublish[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i] ?? throw new ArgumentException("批量发布消息不能包含 null。", nameof(entries));
            if (entry.Payload.Length > MaxPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(entries), entry.Payload.Length, "消息体超过 SonnetMQ 当前单条大小上限。");

            var headers = entry.Headers ?? EmptyHeaders.Instance;
            prepared[i] = new PreparedPublish(
                entry.Payload.ToArray(),
                EncodeHeaders(headers),
                SnapshotHeaders(headers));
        }

        return PublishPrepared(topic, prepared);
    }

    private IReadOnlyList<long> PublishPrepared(string topic, PreparedPublish[] prepared)
    {
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            byte[] topicBytes = EncodeName(topic, nameof(topic));
            var state = GetOrCreateTopic(topic);

            bool groupCommit = _options.GroupCommitPublish
                && _options.OpenMode != SonnetMqOpenMode.SingleFile
                && (_options.FlushOnPublish || _options.SyncOnPublish);

            long mySeq = 0;
            long[] offsets;
            lock (state.SyncRoot)
            {
                offsets = new long[prepared.Length];
                int appendedCount = 0;
                for (int i = 0; i < prepared.Length; i++)
                {
                    var publish = prepared[i];
                    if (TryGetMessageId(publish.Headers, out string? messageId)
                        && messageId is not null
                        && state.TryGetMessageId(messageId, out long existingOffset))
                    {
                        offsets[i] = existingOffset;
                        continue;
                    }

                    long offset = state.NextOffset;
                    var timestamp = DateTimeOffset.UtcNow;
                    var location = WriteRecordAt(state, RecordTypeMessage, topicBytes, publish.HeadersBytes, publish.Payload, offset, timestamp.UtcTicks, flush: false);
                    state.Append(
                        new StoredMessage(topic, offset, timestamp, publish.Headers, publish.Payload, ColdReadable: location.SegmentBaseOffset >= 0),
                        location,
                        _offsetIndexStride,
                        _residentHotTailMaxBytes,
                        _options.MessageIdDeduplicationWindow);
                    offsets[i] = offset;
                    appendedCount++;
                }

                state.AppendedSeq += appendedCount;
                mySeq = state.AppendedSeq;

                // 未启用组提交（含单文件模式）：沿用逐次内联刷盘，锁内完成，语义与逐条刷盘一致。
                if (!groupCommit)
                    FlushPublishBatchIfNeeded(state);
            }

            // 组提交 leader-flush：在 SyncRoot 外合并刷盘，仅刷盘瞬间借回 SyncRoot 序列化于写入者。
            if (groupCommit && mySeq > 0)
                CommitPublishFlush(state, mySeq);

            // 唤醒推送订阅者（#236）：刷盘完成后、SyncRoot 外，避免被唤醒者立刻回争锁。虚假/重复 pulse 无害。
            state.Pulse();
            return offsets;
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    private void CommitPublishFlush(TopicState state, long mySeq)
    {
        // 快路径：我的字节已被此前某个 leader 刷盘覆盖，直接返回（零系统调用）。
        if (Volatile.Read(ref state.FlushedSeq) >= mySeq)
            return;

        lock (state.FlushRoot)
        {
            // 等待 FlushRoot 期间已被覆盖：并发发布者的刷盘顺带带走了我的字节。
            if (state.FlushedSeq >= mySeq)
                return;

            lock (state.SyncRoot)
            {
                long target = state.AppendedSeq;
                state.Writer?.Flush(_options.SyncOnPublish);
                Volatile.Write(ref state.FlushedSeq, target);
            }
        }
    }

    private static IReadOnlyDictionary<string, string> SnapshotHeaders(IReadOnlyDictionary<string, string> headers)
        => headers.Count == 0
            ? EmptyHeaders.Instance
            : new Dictionary<string, string>(headers, StringComparer.Ordinal);

    /// <summary>
    /// 读取指定消费者组尚未确认的消息。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="consumerGroup">消费者组名称。</param>
    /// <param name="maxCount">最多返回消息数。</param>
    /// <returns>按 offset 升序排列的消息。</returns>
    public IReadOnlyList<SonnetMqMessage> Pull(string topic, string consumerGroup, int maxCount)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ValidateConsumerGroup(consumerGroup);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        if (!_topics.TryGetValue(topic, out var state))
            return [];

        lock (state.SyncRoot)
        {
            long next = state.GetConsumerOffset(consumerGroup);
            return AddDeliveryAttemptHeaders(state, consumerGroup, PullFromState(state, next, maxCount));
        }
    }

    /// <summary>
    /// 从指定 Topic offset 开始读取消息，不改变消费者组提交位置。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="offset">起始 offset，包含该 offset。</param>
    /// <param name="maxCount">最多返回消息数。</param>
    /// <returns>按 offset 升序排列的消息。</returns>
    public IReadOnlyList<SonnetMqMessage> Pull(string topic, long offset, int maxCount)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        if (!_topics.TryGetValue(topic, out var state))
            return [];

        lock (state.SyncRoot)
            return PullFromState(state, offset, maxCount);
    }

    /// <summary>
    /// 异步等待 <paramref name="topic"/> 出现 offset ≥ 有效起点的消息（#236 推送订阅）。
    /// 有效起点 = <c>max(fromOffset, 当前 TrimmedBeforeOffset)</c>，返回该有效起点，
    /// 供调用方以此为游标 <see cref="Pull(string, long, int)"/>——从而穿越 retention gap 不空转。
    /// 已有可读消息时立即返回；否则挂起直至下一次 <see cref="Publish"/>/<see cref="PublishMany"/> 唤醒。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="fromOffset">期望的起始 offset（含）。</param>
    /// <param name="cancellationToken">取消令牌（连接关闭时取消，不泄漏等待者）。</param>
    /// <returns>可读起点 offset；从该 offset 起至少有一条消息可 Pull。</returns>
    /// <exception cref="ObjectDisposedException">store 已释放，或释放发生在等待期间。</exception>
    public async ValueTask<long> WaitForMessagesAsync(string topic, long fromOffset, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ArgumentOutOfRangeException.ThrowIfNegative(fromOffset);

        var state = GetOrCreateTopic(topic);
        while (true)
        {
            Task pulse;
            lock (state.SyncRoot)
            {
                if (state.Faulted)
                    throw new ObjectDisposedException(nameof(SonnetMqStore));
                long effective = Math.Max(fromOffset, state.TrimmedBeforeOffset);
                if (state.NextOffset > effective)
                    return effective;

                // 条件不满足：在同一把锁内取 pulse，与发布路径的 append+Pulse、Dispose 的 FaultWaiters 经 SyncRoot
                // 串行化——故障后新建的 pulse 不会发生（先查 Faulted），发布后不会漏唤醒。
                pulse = state.GetOrCreatePulse().Task;
                fromOffset = effective;
            }

            // WaitAsync 的取消注册随任务完成或取消自动释放，取消一个等待者不影响共享 TCS 的其他等待者。
            await pulse.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>幂等登记消费组，保留当前消费位置并参与已确认消息的回收边界。</summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="consumerGroup">消费者组名称。</param>
    /// <returns>现有消费位置；新组从当前最早保留的 offset 开始。</returns>
    public long EnsureConsumerGroup(string topic, string consumerGroup)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            ValidateTopic(topic);
            ValidateConsumerGroup(consumerGroup);
            var state = GetOrCreateTopic(topic);
            lock (state.SyncRoot)
            {
                long next = state.GetConsumerOffset(consumerGroup);
                if (!state.ConsumerOffsets.ContainsKey(consumerGroup))
                {
                    WriteRecord(state, RecordTypeAck, EncodeName(topic, nameof(topic)), EncodeName(consumerGroup, nameof(consumerGroup)),
                        ReadOnlySpan<byte>.Empty, next, DateTimeOffset.UtcNow.UtcTicks);
                    state.SetConsumerOffset(consumerGroup, next);
                }
                return next;
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 确认消费者组已处理到指定 offset。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="consumerGroup">消费者组名称。</param>
    /// <param name="offset">已成功处理的最后一条消息 offset。</param>
    /// <returns>消费者组下一条待消费 offset。</returns>
    public long Ack(string topic, string consumerGroup, long offset)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            ValidateTopic(topic);
            ValidateConsumerGroup(consumerGroup);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);

            byte[] topicBytes = EncodeName(topic, nameof(topic));
            byte[] consumerBytes = EncodeName(consumerGroup, nameof(consumerGroup));

            var state = GetOrCreateTopic(topic);
            lock (state.SyncRoot)
            {
                RequireOrdinaryGroup(state, consumerGroup);
                long acknowledgedNext = offset >= state.NextOffset ? state.NextOffset : offset + 1;
                long next = Math.Max(acknowledgedNext, state.GetConsumerOffset(consumerGroup));
                WriteRecord(state, RecordTypeAck, topicBytes, consumerBytes, ReadOnlySpan<byte>.Empty, next, DateTimeOffset.UtcNow.UtcTicks);
                state.SetConsumerOffset(consumerGroup, next);
                state.ClearDeliveryAttempts(consumerGroup, next);
                TrimAcknowledgedMessages(state, force: false);
                return next;
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 拒绝消费者组当前待处理的消息。未达到最大投递次数时保持消费位点不变，下一次 Pull 会重新返回该消息；
    /// 达到上限后把消息复制到死信 Topic 并推进消费位点。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="consumerGroup">消费者组名称。</param>
    /// <param name="offset">拒绝的消息 offset；必须是该组当前待消费 offset。</param>
    /// <param name="reason">可选的丢弃原因，写入诊断和死信消息头。</param>
    /// <returns>拒绝结果和下一条待消费 offset。</returns>
    public SonnetMqNackResult Nack(string topic, string consumerGroup, long offset, string? reason = null)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            ValidateTopic(topic);
            ValidateConsumerGroup(consumerGroup);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (reason is not null && reason.Length > 1024)
                throw new ArgumentOutOfRangeException(nameof(reason), "nack 原因不能超过 1024 个字符。");

            byte[] topicBytes = EncodeName(topic, nameof(topic));
            byte[] consumerBytes = EncodeName(consumerGroup, nameof(consumerGroup));
            byte[] reasonBytes = reason is null ? [] : Encoding.UTF8.GetBytes(reason);
            var state = GetOrCreateTopic(topic);
            lock (state.SyncRoot)
            {
                RequireOrdinaryGroup(state, consumerGroup);
                long next = state.GetConsumerOffset(consumerGroup);
                if (offset != next)
                    throw new ArgumentException($"只能拒绝消费者组当前 offset {next}，收到 {offset}。", nameof(offset));
                if (offset >= state.NextOffset)
                    throw new ArgumentOutOfRangeException(nameof(offset), "不能拒绝尚未发布的消息。");

                WriteRecord(state, RecordTypeNack, topicBytes, consumerBytes, reasonBytes, offset, DateTimeOffset.UtcNow.UtcTicks);
                int attempt = state.IncrementDeliveryAttempt(consumerGroup, offset, reason);

                int maxAttempts = _options.MaxDeliveryAttempts;
                if (maxAttempts <= 0 || attempt < maxAttempts)
                    return new SonnetMqNackResult(next, attempt, false, null);

                IReadOnlyList<SonnetMqMessage> originals = PullFromState(state, offset, 1);
                if (originals.Count == 0 || originals[0].Offset != offset)
                    throw new InvalidDataException($"无法读取待转入死信的消息 offset {offset}。");
                SonnetMqMessage original = originals[0];

                if (string.IsNullOrWhiteSpace(_options.DeadLetterTopicSuffix))
                    throw new InvalidOperationException("MaxDeliveryAttempts 启用时 DeadLetterTopicSuffix 不能为空。");
                string deadLetterTopic = topic + _options.DeadLetterTopicSuffix;
                ValidateTopic(deadLetterTopic);
                var headers = new Dictionary<string, string>(original.Headers, StringComparer.Ordinal)
                {
                    ["x-original-topic"] = topic,
                    ["x-original-consumer-group"] = consumerGroup,
                    ["x-original-offset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["x-delivery-attempts"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["x-dead-letter-reason"] = reason ?? string.Empty,
                };
                // 源消息 ID 不能充当死信 ID：同一消息的两组失败必须独立。
                // 同一组写完 DLQ、尚未写 ACK 就中断时，保留窗口内重试复用原死信。
                if (original.Headers.TryGetValue(MessageIdHeader, out var originalId))
                    headers["x-original-message-id"] = originalId;
                string identity = FormattableString.Invariant($"{topic}\n{consumerGroup}\n{offset}");
                headers[MessageIdHeader] = "dlq-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                long deadLetterOffset = Publish(deadLetterTopic, original.Payload, new SonnetMqPublishOptions(headers));
                var published = Pull(deadLetterTopic, deadLetterOffset, 1);
                if (published.Count != 1 || published[0].Offset != deadLetterOffset
                    || published[0].Headers.GetValueOrDefault("x-original-topic") != topic
                    || published[0].Headers.GetValueOrDefault("x-original-offset") != headers["x-original-offset"]
                    || published[0].Headers.GetValueOrDefault("x-original-consumer-group") != consumerGroup
                    || !published[0].Payload.AsSpan().SequenceEqual(original.Payload))
                    throw new InvalidDataException("死信身份或内容无法核对，源位点未推进。");
                BeforeDeadLetterAckTestHook?.Invoke();
                long acknowledgedNext = offset >= state.NextOffset ? state.NextOffset : offset + 1;
                long nextOffset = Math.Max(acknowledgedNext, state.GetConsumerOffset(consumerGroup));
                WriteRecord(state, RecordTypeAck, topicBytes, consumerBytes, ReadOnlySpan<byte>.Empty, nextOffset, DateTimeOffset.UtcNow.UtcTicks);
                state.SetConsumerOffset(consumerGroup, nextOffset);
                state.MarkDeadLettered(reason);
                state.ClearDeliveryAttempts(consumerGroup, nextOffset);
                TrimAcknowledgedMessages(state, force: false);
                return new SonnetMqNackResult(nextOffset, attempt, true, deadLetterOffset);
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 重置消费者组位点。重置记录会写入队列日志并在重开后恢复。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="consumerGroup">消费者组名称。</param>
    /// <param name="mode">重置目标模式。</param>
    /// <param name="value">Time 模式使用 UTC ticks；Explicit 模式使用 offset；其它模式忽略。</param>
    /// <returns>重置后的下一条待消费 offset。</returns>
    public long ResetConsumerOffset(
        string topic,
        string consumerGroup,
        SonnetMqOffsetResetMode mode,
        long value = 0)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            ValidateTopic(topic);
            ValidateConsumerGroup(consumerGroup);
            if (!Enum.IsDefined(mode))
                throw new ArgumentOutOfRangeException(nameof(mode));
            if ((mode is SonnetMqOffsetResetMode.Explicit or SonnetMqOffsetResetMode.Time) && value < 0)
                throw new ArgumentOutOfRangeException(nameof(value));

            byte[] topicBytes = EncodeName(topic, nameof(topic));
            byte[] consumerBytes = EncodeName(consumerGroup, nameof(consumerGroup));
            var state = GetOrCreateTopic(topic);
            lock (state.SyncRoot)
            {
                RequireOrdinaryGroup(state, consumerGroup);
                long target = mode switch
                {
                    SonnetMqOffsetResetMode.Earliest => state.TrimmedBeforeOffset,
                    SonnetMqOffsetResetMode.Latest => state.NextOffset,
                    SonnetMqOffsetResetMode.Explicit => Math.Clamp(value, state.TrimmedBeforeOffset, state.NextOffset),
                    SonnetMqOffsetResetMode.Time => FindOffsetAtOrAfter(state, new DateTimeOffset(value, TimeSpan.Zero)),
                    _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                };

                byte[] meta = new byte[1 + sizeof(long) + consumerBytes.Length];
                meta[0] = (byte)mode;
                BinaryPrimitives.WriteInt64LittleEndian(meta.AsSpan(1), value);
                consumerBytes.CopyTo(meta.AsSpan(1 + sizeof(long)));
                WriteRecord(state, RecordTypeOffsetReset, topicBytes, meta, ReadOnlySpan<byte>.Empty, target, DateTimeOffset.UtcNow.UtcTicks);
                state.ResetConsumerOffset(consumerGroup, target);
                state.ClearDeliveryAttempts(consumerGroup, target);
                return target;
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 写入 retention tombstone，并删除 tombstone 之前的内存消息和可安全清理的旧段。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <param name="beforeOffset">裁剪该 offset 之前的消息，不包含该 offset。</param>
    /// <returns>实际保留的第一条 offset。</returns>
    public long TombstoneBefore(string topic, long beforeOffset)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            ValidateTopic(topic);
            ArgumentOutOfRangeException.ThrowIfNegative(beforeOffset);

            byte[] topicBytes = EncodeName(topic, nameof(topic));
            var state = GetOrCreateTopic(topic);
            lock (state.SyncRoot)
            {
                long cutoff = Math.Min(beforeOffset, state.NextOffset);
                if (cutoff > ReliableRetentionLimit(state))
                    throw new ArgumentException("mq_reliable_consumer_required: 不能裁剪可靠消费组未确认的消息。", nameof(beforeOffset));
                if (cutoff <= state.TrimmedBeforeOffset)
                    return state.TrimmedBeforeOffset;

                WriteRecord(state, RecordTypeTombstone, topicBytes, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, cutoff, DateTimeOffset.UtcNow.UtcTicks);
                state.ApplyTombstone(cutoff);
                DeleteRetiredSegments(state);
                return state.TrimmedBeforeOffset;
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 按当前 time / size retention 配置同步执行一次裁剪。
    /// </summary>
    public void TrimRetention()
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
                return;

            // MQ7：只锁被裁剪的单个 topic，文件系统调用不再阻塞其它 topic 的 publish/pull。
            foreach (var state in _topics.Values)
            {
                lock (state.SyncRoot)
                {
                    TrimAcknowledgedMessages(state, force: true);
                    TrimTopicRetention(state);
                }
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>
    /// 获取 Topic 统计信息。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <returns>统计快照；Topic 不存在时返回空统计。</returns>
    public SonnetMqTopicStats GetStats(string topic)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);

        if (!_topics.TryGetValue(topic, out var state))
            return new SonnetMqTopicStats(topic, 0, 0, new Dictionary<string, long>(StringComparer.Ordinal));

        lock (state.SyncRoot)
            return SnapshotStats(state);
    }

    internal bool HasRetainedMessages(string topic)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        if (!_topics.TryGetValue(topic, out var state))
            return false;

        lock (state.SyncRoot)
            return state.NextOffset > state.TrimmedBeforeOffset;
    }

    /// <summary>
    /// 获取 Topic 的积压、重投和死信诊断信息。
    /// </summary>
    /// <param name="topic">Topic 名称。</param>
    /// <returns>只读诊断快照。</returns>
    public SonnetMqTopicDiagnostics GetDiagnostics(string topic)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        if (!_topics.TryGetValue(topic, out var state))
            return new SonnetMqTopicDiagnostics(topic, 0, 0, new Dictionary<string, long>(StringComparer.Ordinal), 0, 0, null);

        lock (state.SyncRoot)
            return state.SnapshotDiagnostics();
    }

    /// <summary>
    /// 枚举当前所有 topic 的统计快照。只读，不改变任何队列状态。
    /// </summary>
    /// <returns>按 topic 名称升序排列的统计快照。</returns>
    public IReadOnlyList<SonnetMqTopicStats> ListTopicStats()
    {
        EnsureNotDisposed();

        var result = new List<SonnetMqTopicStats>(_topics.Count);
        foreach (var state in _topics.Values)
        {
            lock (state.SyncRoot)
                result.Add(SnapshotStats(state));
        }

        result.Sort(static (a, b) => string.CompareOrdinal(a.Topic, b.Topic));
        return result;
    }

    private static SonnetMqTopicStats SnapshotStats(TopicState state)
        => new(
            state.Topic,
            state.NextOffset - state.TrimmedBeforeOffset,
            state.NextOffset,
            new Dictionary<string, long>(state.ConsumerOffsets, StringComparer.Ordinal));

    /// <summary>
    /// 将当前写缓冲刷新到文件。
    /// </summary>
    /// <param name="flushToDisk">是否请求持久化到磁盘。</param>
    public void Flush(bool flushToDisk = false)
    {
        EnsureNotDisposed();
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
            {
                lock (_globalSync)
                    _singleFileStream?.Flush(flushToDisk);
                return;
            }

            foreach (var state in _topics.Values)
            {
                lock (state.SyncRoot)
                    state.Writer?.Flush(flushToDisk);
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<Exception>? failures = null;
        lock (_globalSync)
        {
            if (_disposed) return;
            try { _retentionCts?.Cancel(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }
        try { _retentionWorker?.Join(TimeSpan.FromSeconds(2)); }
        catch (Exception failure) { (failures ??= []).Add(failure); }

        bool ownsClose = false;
        _snapshotGate.EnterWriteLock();
        try
        {
            lock (_globalSync)
            {
                ownsClose = !_disposed;
                if (ownsClose) _disposed = true;
            }
            if (ownsClose)
            {
                try { CloseInbox(); }
                catch (Exception failure) { (failures ??= []).Add(failure); }
                try { _retentionCts?.Dispose(); }
                catch (Exception failure) { (failures ??= []).Add(failure); }
                foreach (var state in _topics.Values)
                {
                    // 一个 Topic 关闭失败不能跳过其它 writer 和缓存；租约一直保留到全部 owned 资源尝试关闭。
                    lock (state.SyncRoot)
                    {
                        try { state.FaultWaiters(new ObjectDisposedException(nameof(SonnetMqStore))); }
                        catch (Exception failure) { (failures ??= []).Add(failure); }
                        try
                        {
                            state.Dispose();
                            AfterTopicDisposeTestHook?.Invoke(state.Topic);
                        }
                        catch (Exception failure) { (failures ??= []).Add(failure); }
                    }
                }
                try { _handleCache.Dispose(); }
                catch (Exception failure) { (failures ??= []).Add(failure); }

                lock (_globalSync)
                {
                    try { _singleFileStream?.Dispose(); }
                    catch (Exception failure) { (failures ??= []).Add(failure); }
                }
            }
        }
        finally
        {
            _snapshotGate.ExitWriteLock();
            if (ownsClose)
            {
                try { ReleaseDirectoryOwnership(); }
                catch (Exception failure) { (failures ??= []).Add(failure); }
            }
        }
        if (failures?.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures?.Count > 1) throw new AggregateException("SonnetMQ 关闭多个 owned 资源失败。", failures);
    }

    private string RootDirectory => Path.GetFullPath(_options.Path);

    private void OpenSingleFile()
    {
        string logPath = Path.GetFullPath(_options.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        _singleFileStream = OpenLogStream(logPath);
    }

    private void Replay(CancellationToken cancellationToken)
    {
        if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
        {
            // 单文件模式的唯一日志同时也是活跃文件，只允许收敛其物理尾部撕裂。
            ReplayStream(
                _singleFileStream ?? throw new InvalidOperationException("Single-file stream is not open."),
                null,
                repairTornTail: true, cancellationToken: cancellationToken);
            return;
        }

        string legacyLogPath = Path.Combine(RootDirectory, "sonnetmq.log");
        if (File.Exists(legacyLogPath))
        {
            using var legacy = File.Open(legacyLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            ReplayStream(legacy, null, cancellationToken: cancellationToken);
        }

        using var replay = new SegmentReplayReader();
        foreach (string topicDirectory in Directory.EnumerateDirectories(RootDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 根目录可能包含其它模型或运维目录，仅恢复有效 Topic 名称对应的目录。
            if (!TryDecodeTopicDirectory(Path.GetFileName(topicDirectory), out string topic))
                continue;

            var state = GetOrCreateTopic(topic);
            var expectedTopic = Encoding.UTF8.GetBytes(topic);
            string[] segmentPaths = EnumerateSegmentPaths(topicDirectory).ToArray();
            for (int index = 0; index < segmentPaths.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string segmentPath = segmentPaths[index];
                long baseOffset = ParseSegmentBaseOffset(segmentPath);
                state.AddSegment(new SegmentState(segmentPath, baseOffset));
                bool isActiveSegment = index == segmentPaths.Length - 1;
                using var stream = File.Open(
                    segmentPath,
                    FileMode.Open,
                    isActiveSegment ? FileAccess.ReadWrite : FileAccess.Read,
                    FileShare.Read);
                replay.BeginSegment(stream, expectedTopic);
                if (!isActiveSegment && _recoveryDirectory is not null && state.HotMessageCount == 0)
                    ReplaySealedSegment(stream, state, baseOffset, replay, cancellationToken);
                else
                    ReplayStream(stream, state, baseOffset, isActiveSegment, replay, cancellationToken);
                ReplayedSegments++;
                ReplaySegmentBytes += replay.Length;
            }
        }
    }

    /// <summary>重放单个日志流；仅最后活跃段允许收敛可证明位于物理尾部的不完整记录。</summary>
    private void ReplayStream(
        Stream stream,
        TopicState? knownTopicState,
        long segmentBaseOffset = -1,
        bool repairTornTail = false,
        SegmentReplayReader? replay = null,
        CancellationToken cancellationToken = default,
        RecoverySummary? summary = null)
    {
        if (replay is null)
            stream.Seek(0, SeekOrigin.Begin);
        Span<byte> header = stackalloc byte[HeaderSize];
        long recordPosition = 0;

        // 目录持有独占实例租约，按初始段长顺序重放，结束时复核长度。旧共享日志维持原有流行为。
        while (recordPosition < (replay?.Length ?? stream.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long remainingBytes = (replay?.Length ?? stream.Length) - recordPosition;
            if (remainingBytes < HeaderSize)
            {
                if (repairTornTail)
                {
                    RepairTail();
                    return;
                }
                throw new InvalidDataException("SonnetMQ log header is truncated.");
            }

            if (replay is null)
                ReadExactOrThrow(stream, header);
            else
                replay.Read(recordPosition, header);
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            byte type = header[6];
            int topicLength = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            int metaLength = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
            long offsetOrNext = BinaryPrimitives.ReadInt64LittleEndian(header[20..]);
            long ticks = BinaryPrimitives.ReadInt64LittleEndian(header[28..]);

            if (magic != Magic || !IsSupportedVersion(version) || topicLength < 0 || metaLength < 0 || payloadLength < 0
                || offsetOrNext < 0 || (type == RecordTypeMessage && offsetOrNext == long.MaxValue))
            {
                if (repairTornTail && IsZeroFilledTail(stream, recordPosition, cancellationToken))
                {
                    RepairTail();
                    return;
                }
                throw new InvalidDataException("SonnetMQ log header is invalid.");
            }
            if (topicLength > MaxNameBytes || metaLength > MaxHeadersBytes || payloadLength > MaxPayloadBytes)
                throw new InvalidDataException("SonnetMQ log record exceeds configured bounds.");

            long recordBytes = HeaderSize + (long)topicLength + metaLength + payloadLength;
            if (recordBytes > remainingBytes)
            {
                if (repairTornTail)
                {
                    RepairTail();
                    return;
                }
                throw new InvalidDataException("SonnetMQ log record is truncated.");
            }

            // 原生目录段可以按定位索引冷读。若旧共享日志仍有常驻记录，保留该主题既有的连续热尾。
            if (type == RecordTypeMessage && replay is not null
                && knownTopicState is { HotMessageCount: 0 })
            {
                // 即使跳过正文，也必须绑定段所属主题，避免错放的段推进另一主题位点。
                string? messageId = replay.ReadMessageId(recordPosition + HeaderSize, topicLength, metaLength, payloadLength,
                    summary is not null || (_options.MessageIdDeduplicationWindow > 0 && offsetOrNext >= knownTopicState.TrimmedBeforeOffset));
                // DATETIME 的范围校验与旧重放一致。消息体根据已验证的记录长度跳过，拉取时再读取。
                _ = new DateTimeOffset(ticks, TimeSpan.Zero);
                summary?.AppendMessage(offsetOrNext, recordPosition, messageId);
                knownTopicState.ReplayColdMessage(offsetOrNext, new RecordLocation(segmentBaseOffset, recordPosition),
                    _offsetIndexStride, _options.MessageIdDeduplicationWindow,
                    _options.MessageIdDeduplicationWindow > 0 ? messageId : null);
                recordPosition += recordBytes;
                continue;
            }

            byte[] topicBytes = ArrayPool<byte>.Shared.Rent(topicLength);
            byte[] metaBytes = ArrayPool<byte>.Shared.Rent(Math.Max(metaLength, 1));
            byte[] payload = ArrayPool<byte>.Shared.Rent(Math.Max(payloadLength, 1));
            try
            {
                if (replay is null)
                {
                    ReadExactOrThrow(stream, topicBytes.AsSpan(0, topicLength));
                    ReadExactOrThrow(stream, metaBytes.AsSpan(0, metaLength));
                    ReadExactOrThrow(stream, payload.AsSpan(0, payloadLength));
                }
                else
                {
                    long start = recordPosition + HeaderSize;
                    replay.Read(start, topicBytes.AsSpan(0, topicLength));
                    replay.Read(start + topicLength, metaBytes.AsSpan(0, metaLength));
                    replay.Read(start + topicLength + metaLength, payload.AsSpan(0, payloadLength));
                }

                string topic = Encoding.UTF8.GetString(topicBytes.AsSpan(0, topicLength));
                if (knownTopicState is not null && topic != knownTopicState.Topic)
                    throw new InvalidDataException("SonnetMQ 日志主题与段目录不匹配。");
                var state = knownTopicState ?? GetOrCreateTopic(topic);

                if (type == RecordTypeMessage)
                {
                    var headers = DecodeHeaders(metaBytes.AsSpan(0, metaLength));
                    var body = payload.AsSpan(0, payloadLength).ToArray();
                    state.Append(
                        new StoredMessage(topic, offsetOrNext, new DateTimeOffset(ticks, TimeSpan.Zero), headers, body, ColdReadable: segmentBaseOffset >= 0),
                        new RecordLocation(segmentBaseOffset, recordPosition),
                        _offsetIndexStride,
                        _residentHotTailMaxBytes,
                        _options.MessageIdDeduplicationWindow);
                }
                else
                {
                    var meta = metaBytes.AsSpan(0, metaLength);
                    var body = payload.AsSpan(0, payloadLength);
                    ApplyControl(state, type, offsetOrNext, meta, body);
                    summary?.AppendControl(type, offsetOrNext, meta, body);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(topicBytes);
                ArrayPool<byte>.Shared.Return(metaBytes);
                ArrayPool<byte>.Shared.Return(payload);
            }

            recordPosition += HeaderSize + topicLength + metaLength + payloadLength;
        }
        VerifyLength();

        void VerifyLength()
        {
            if (replay is not null && stream.Length != replay.Length)
                throw new InvalidDataException("SonnetMQ 重放期间段长度发生变化。");
        }

        void RepairTail()
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyLength();
            TruncateTornTail(stream, recordPosition);
        }
    }

    /// <summary>原始记录与摘要共用控制事件处理，保留跨段的投递次数、组位点和裁剪语义。</summary>
    private void ApplyControl(TopicState state, byte type, long offsetOrNext, ReadOnlySpan<byte> meta, ReadOnlySpan<byte> payload)
    {
        if (type != RecordTypeReliableAck && !meta.IsEmpty && meta[0] == ReliableMetaTag)
            throw new InvalidDataException("SonnetMQ 可靠消费控制记录类型损坏。");
        if (type == RecordTypeReliableAck)
        {
            RestoreReliableConsumer(state, offsetOrNext, meta, payload);
        }
        else if (type == RecordTypeAck)
        {
            string consumerGroup = Encoding.UTF8.GetString(meta);
            ValidateOrdinaryControl(state, consumerGroup);
            state.SetConsumerOffset(consumerGroup, Math.Min(offsetOrNext, state.NextOffset));
            long deadLetteredOffset = offsetOrNext - 1;
            if (_options.MaxDeliveryAttempts > 0
                && deadLetteredOffset >= 0
                && state.GetDeliveryAttempt(consumerGroup, deadLetteredOffset) >= _options.MaxDeliveryAttempts)
                state.MarkDeadLettered(state.GetDeliveryReason(consumerGroup, deadLetteredOffset));
            state.ClearDeliveryAttempts(consumerGroup, offsetOrNext);
        }
        else if (type == RecordTypeNack)
        {
            string consumerGroup = Encoding.UTF8.GetString(meta);
            ValidateOrdinaryControl(state, consumerGroup);
            state.IncrementDeliveryAttempt(consumerGroup, offsetOrNext, Encoding.UTF8.GetString(payload));
        }
        else if (type == RecordTypeOffsetReset)
        {
            if (meta.Length < 1 + sizeof(long))
                throw new InvalidDataException("SonnetMQ offset reset record metadata is truncated.");
            string consumerGroup = Encoding.UTF8.GetString(meta[(1 + sizeof(long))..]);
            ValidateOrdinaryControl(state, consumerGroup);
            state.ResetConsumerOffset(consumerGroup, Math.Min(offsetOrNext, state.NextOffset));
            state.ClearDeliveryAttempts(consumerGroup, offsetOrNext);
        }
        else if (type == RecordTypeTombstone)
        {
            state.ApplyTombstone(offsetOrNext);
        }
        else
        {
            throw new InvalidDataException($"SonnetMQ log record type {type} is not supported.");
        }
    }

    /// <summary>确认从当前记录起点到物理文件尾部全部为零，避免把中间非零损坏误判为撕裂尾部。</summary>
    private static bool IsZeroFilledTail(Stream stream, long recordPosition, CancellationToken cancellationToken)
    {
        stream.Seek(recordPosition, SeekOrigin.Begin);
        Span<byte> buffer = stackalloc byte[4096];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer[..read].ContainsAnyExcept((byte)0))
                return false;
        }
        return true;
    }

    private static bool IsSupportedVersion(ushort version)
        => version is LegacyVersion or Version;

    /// <summary>把最后活跃段截到上一条完整记录，并同步元数据和内容后继续启动。</summary>
    private static void TruncateTornTail(Stream stream, long validLength)
    {
        if (!stream.CanWrite)
            throw new InvalidDataException("SonnetMQ active segment tail cannot be repaired on a read-only stream.");

        stream.SetLength(validLength);
        stream.Seek(validLength, SeekOrigin.Begin);
        if (stream is FileStream fileStream)
            fileStream.Flush(flushToDisk: true);
        else
            stream.Flush();
    }

    private void SeekWritableSegmentsToEnd()
    {
        if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
        {
            _singleFileStream?.Seek(0, SeekOrigin.End);
            return;
        }

        foreach (var state in _topics.Values)
            EnsureWriter(state);
    }

    private void WriteRecord(
        TopicState state,
        byte type,
        ReadOnlySpan<byte> topic,
        ReadOnlySpan<byte> meta,
        ReadOnlySpan<byte> payload,
        long offsetOrNext,
        long ticks,
        bool flush = true)
        => WriteRecordAt(state, type, topic, meta, payload, offsetOrNext, ticks, flush);

    /// <summary>
    /// 写入一条记录，返回其在所属段文件内的起始字节位置与所属段 baseOffset（供消息记录填充位置索引）。
    /// 非消息记录（ack/tombstone）调用方忽略返回值。
    /// </summary>
    private RecordLocation WriteRecordAt(
        TopicState state,
        byte type,
        ReadOnlySpan<byte> topic,
        ReadOnlySpan<byte> meta,
        ReadOnlySpan<byte> payload,
        long offsetOrNext,
        long ticks,
        bool flush = true,
        bool allowRoll = true)
    {
        CheckReliableWriteHealth(state);
        FileStream stream = allowRoll
            ? GetWritableStream(state, HeaderSize + topic.Length + meta.Length + payload.Length, type == RecordTypeReliableAck)
            : state.Writer ?? throw new InvalidOperationException("消费位点检查点缺少活动段。");
        // 单文件模式无 per-topic 段边界、不可冷读：SegmentBaseOffset=-1 哨兵（Append 据此跳过位置索引并钉住常驻）。
        long segmentBaseOffset = _options.OpenMode == SonnetMqOpenMode.SingleFile ? -1 : state.Segments[^1].BaseOffset;
        long position = stream.Position;

        // MQ5：把定长头 + topic + meta 合并进一个租借缓冲区一次写出，payload 单独直写（大 payload 免二次拷贝）。
        int prefixLength = HeaderSize + topic.Length + meta.Length;
        byte[] rented = ArrayPool<byte>.Shared.Rent(prefixLength);
        try
        {
            Span<byte> prefix = rented.AsSpan(0, prefixLength);
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, Magic);
            BinaryPrimitives.WriteUInt16LittleEndian(prefix[4..], Version);
            prefix[6] = type;
            prefix[7] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(prefix[8..], topic.Length);
            BinaryPrimitives.WriteInt32LittleEndian(prefix[12..], meta.Length);
            BinaryPrimitives.WriteInt32LittleEndian(prefix[16..], payload.Length);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[20..], offsetOrNext);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[28..], ticks);
            topic.CopyTo(prefix[HeaderSize..]);
            meta.CopyTo(prefix[(HeaderSize + topic.Length)..]);

            stream.Write(prefix);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        if (!payload.IsEmpty)
            stream.Write(payload);

        if (flush && (_options.FlushOnPublish || _options.SyncOnPublish))
            stream.Flush(_options.SyncOnPublish);

        return new RecordLocation(segmentBaseOffset, position);
    }

    private FileStream GetWritableStream(TopicState state, long recordBytes, bool reliableControl)
    {
        if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
            return _singleFileStream ?? throw new InvalidOperationException("Single-file stream is not open.");

        EnsureWriter(state);
        if (state.Writer!.Position > 0 && state.Writer.Position + recordBytes > _options.SegmentMaxBytes)
        {
            // 组提交下滚段前先把旧段刷到所配置持久层：Dispose 仅 OS-flush 缓冲，不 fsync。
            // 若不在此 fsync，SyncOnPublish 时旧段里延迟刷盘的记录可能被后续「刷新段」的 leader
            // 误判为已持久（FlushedSeq 覆盖），实则只在 OS 页缓存 → 掉电丢失（比照旧逐条内联 fsync 语义）。
            if (_options.SyncOnPublish || reliableControl || state.ReliableOffsets.Count != 0)
                state.Writer.Flush(flushToDisk: true);
            state.Writer.Dispose();
            state.Writer = null;
            state.AddSegment(new SegmentState(SegmentPath(state.Topic, state.NextOffset), state.NextOffset));
            EnsureWriter(state);
        }

        return state.Writer!;
    }

    private void EnsureWriter(TopicState state)
    {
        if (state.Writer is not null)
            return;

        Directory.CreateDirectory(TopicDirectory(state.Topic));
        var segment = state.Segments.Count == 0
            ? new SegmentState(SegmentPath(state.Topic, state.NextOffset), state.NextOffset)
            : state.Segments[^1];
        if (state.Segments.Count == 0)
            state.AddSegment(segment);

        state.Writer = OpenLogStream(segment.Path);
        state.Writer.Seek(0, SeekOrigin.End);
    }

    private void FlushPublishBatchIfNeeded(TopicState state)
    {
        if (_options.FlushOnPublish || _options.SyncOnPublish)
        {
            var stream = _options.OpenMode == SonnetMqOpenMode.SingleFile ? _singleFileStream : state.Writer;
            stream?.Flush(_options.SyncOnPublish);
        }
    }

    private IReadOnlyList<SonnetMqMessage> PullFromState(TopicState state, long offset, int maxCount)
    {
        long effectiveOffset = Math.Max(offset, state.TrimmedBeforeOffset);
        if (effectiveOffset >= state.NextOffset)
            return [];

        // 目标命中常驻热尾（keeping-up 消费者）：纯内存路径，零回归。
        if (state.IsHot(effectiveOffset))
            return PullHot(state, effectiveOffset, maxCount);

        return PullColdThenHot(state, effectiveOffset, maxCount);
    }

    private static IReadOnlyList<SonnetMqMessage> PullHot(TopicState state, long effectiveOffset, int maxCount,
        long payloadBudget = long.MaxValue)
    {
        int start = state.FindFirstIndexAtOrAfter(effectiveOffset);
        if (start >= state.HotMessageCount)
            return [];

        int count = Math.Min(maxCount, state.HotMessageCount - start);
        var result = new SonnetMqMessage[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = ToMessage(state.GetHotMessage(i + start));
            payloadBudget -= result[i].Payload.Length;
            if (payloadBudget <= 0 && i + 1 < count)
                return new ArraySegment<SonnetMqMessage>(result, 0, i + 1);
        }
        return result;
    }

    private static SonnetMqMessage ToMessage(StoredMessage message)
        => new(message.Topic, message.Offset, message.TimestampUtc, message.Headers, message.Payload.ToArray());

    private static IReadOnlyList<SonnetMqMessage> AddDeliveryAttemptHeaders(
        TopicState state,
        string consumerGroup,
        IReadOnlyList<SonnetMqMessage> messages)
    {
        if (messages.Count == 0 || !state.HasDeliveryAttempts(consumerGroup))
            return messages;

        SonnetMqMessage[] result = new SonnetMqMessage[messages.Count];
        for (int i = 0; i < messages.Count; i++)
        {
            SonnetMqMessage message = messages[i];
            int attempt = state.GetDeliveryAttempt(consumerGroup, message.Offset);
            if (attempt == 0)
            {
                result[i] = message;
                continue;
            }

            var headers = new Dictionary<string, string>(message.Headers, StringComparer.Ordinal)
            {
                ["x-delivery-attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            result[i] = message with { Headers = headers };
        }

        return result;
    }

    private static bool TryGetMessageId(
        IReadOnlyDictionary<string, string> headers,
        out string? messageId)
    {
        if (headers.TryGetValue(MessageIdHeader, out string? value)
            && !string.IsNullOrWhiteSpace(value)
            && Encoding.UTF8.GetByteCount(value) <= MaxMessageIdBytes)
        {
            messageId = value;
            return true;
        }

        messageId = null;
        return false;
    }

    private long FindOffsetAtOrAfter(TopicState state, DateTimeOffset timestampUtc)
    {
        long threshold = timestampUtc.UtcTicks;
        // 仅扫描保留的冷区。尚未刷新且已经逐出热尾的消息也必须可见。
        // 热尾还可能包含比目录段更早的 legacy 日志，直接按内存顺序查找。
        if (state.TrimmedBeforeOffset < state.HotTailStartOffset)
        {
            state.Writer?.Flush(flushToDisk: false);
            foreach (SegmentState segment in state.Segments)
            {
                if (segment.BaseOffset >= state.HotTailStartOffset)
                    break;
                using var lease = _handleCache.Acquire(segment.Path);
                long length = RandomAccess.GetLength(lease.Handle);
                long position = 0;
                while (TryReadRecordAt(lease.Handle, position, length, long.MaxValue, long.MaxValue, out var record, out long nextPosition))
                {
                    position = nextPosition;
                    if (record.Type != RecordTypeMessage || record.Offset < state.TrimmedBeforeOffset)
                        continue;
                    if (record.Offset >= state.HotTailStartOffset)
                        break;
                    if (record.Ticks >= threshold)
                        return record.Offset;
                }
            }
        }

        for (int i = 0; i < state.HotMessageCount; i++)
        {
            StoredMessage message = state.GetHotMessage(i);
            if (message.TimestampUtc.UtcTicks >= threshold)
                return message.Offset;
        }

        return state.NextOffset;
    }

    /// <summary>
    /// 冷读：目标 offset 已被逐出常驻热尾，经稀疏位置索引取锚点、通过有界只读句柄 LRU 从段文件按需读盘，
    /// 从锚点顺序解码跳到目标 offset，再连续读 maxCount 条；跨越冷/热边界时无缝续读常驻热尾。
    /// 单文件模式不驱逐（全量常驻），故不会走到此路径。
    /// </summary>
    private IReadOnlyList<SonnetMqMessage> PullColdThenHot(TopicState state, long effectiveOffset, int maxCount,
        long payloadBudget = long.MaxValue)
    {
        if (!state.TryGetColdAnchor(effectiveOffset, out var anchor))
            return state.IsHot(effectiveOffset) ? PullHot(state, effectiveOffset, maxCount, payloadBudget) : [];

        // 冷读前把写缓冲推到 OS 页缓存，确保尚未刷盘的已逐出记录在磁盘可见（RandomAccess 读页缓存）。
        state.Writer?.Flush(flushToDisk: false);

        var results = new List<SonnetMqMessage>(Math.Min(maxCount, 1024));
        long next = effectiveOffset;
        int segmentIndex = FindSegmentIndex(state, anchor.SegmentBaseOffset);
        long position = anchor.FilePosition;
        using var window = maxCount >= 8 ? new ColdReadWindow() : null;

        while (results.Count < maxCount && next < state.NextOffset)
        {
            // 一旦推进到常驻热尾起点，剩余部分直接走内存，避免读已在内存的记录。
            if (state.IsHot(next))
            {
                foreach (var message in PullHot(state, next, maxCount - results.Count, payloadBudget))
                    results.Add(message);
                break;
            }

            if (segmentIndex < 0 || segmentIndex >= state.Segments.Count)
                break;

            var segment = state.Segments[segmentIndex];
            using var lease = _handleCache.Acquire(segment.Path);
            AfterColdHandleAcquireTestHook?.Invoke(state.Topic);
            SafeFileHandle handle = lease.Handle;
            long length = RandomAccess.GetLength(handle);
            window?.Reset();

            bool advancedSegment = false;
            while (results.Count < maxCount && position < length)
            {
                if (!TryReadRecordAt(
                    handle,
                    position,
                    length,
                    next,
                    state.HotTailStartOffset,
                    out var record,
                    out long nextPosition,
                    window))
                    break;
                position = nextPosition;

                if (record.Type != RecordTypeMessage)
                    continue;
                if (record.Offset < next)
                    continue;
                if (state.IsHot(record.Offset))
                {
                    // 冷段结束和热尾开始之间可能有缺失段。只推进本次读取的位置。
                    next = record.Offset;
                    advancedSegment = true;
                    break;
                }

                results.Add(new SonnetMqMessage(
                    state.Topic,
                    record.Offset,
                    new DateTimeOffset(record.Ticks, TimeSpan.Zero),
                    record.Headers,
                    record.Payload));
                next = record.Offset + 1;
                payloadBudget -= record.Payload.Length;
                if ((results.Count == maxCount || payloadBudget <= 0) && !state.IsHot(next))
                    state.RememberColdPosition(next, segment.BaseOffset, position);
                if (payloadBudget <= 0)
                    return results;
            }

            if (advancedSegment)
                continue;

            // 当前段读尽仍未满足：续读下一段（跨段冷读）。
            segmentIndex++;
            position = 0;
        }

        return results;
    }

    private static int FindSegmentIndex(TopicState state, long baseOffset)
    {
        int left = 0, right = state.Segments.Count - 1;
        while (left <= right)
        {
            int mid = left + ((right - left) / 2);
            long candidate = state.Segments[mid].BaseOffset;
            if (candidate == baseOffset)
                return mid;
            if (candidate < baseOffset)
                left = mid + 1;
            else
                right = mid - 1;
        }
        return -1;
    }

    // 批拉首次命中后借用 64 KiB，启动重放独占更大的窗口，跨段失效。
    private sealed class ColdReadWindow(int capacity = 64 * 1024) : IDisposable
    {
        private byte[]? _buffer;
        private long _start;
        private int _count;

        public void Reset() => _count = 0;

        public ReadOnlySpan<byte> Slice(long position, int size)
        {
            long index = position - _start;
            return index >= 0 && index <= _count - size
                ? _buffer.AsSpan((int)index, size) : default;
        }

        public ReadOnlySpan<byte> ReadBody(SafeFileHandle handle, long position, int size, long length, bool shortRead = false)
        {
            if (size > capacity)
                return default;
            var cached = Slice(position, size);
            if (cached.Length == size)
                return cached;

            _buffer ??= ArrayPool<byte>.Shared.Rent(capacity);
            _start = position;
            int prefetch = shortRead ? Math.Max(size, 4096) : capacity;
            _count = (int)Math.Min(prefetch, length - position);
            ReadExactAt(handle, _buffer.AsSpan(0, _count), position);
            return _buffer.AsSpan(0, size);
        }

        public void Dispose()
        {
            if (_buffer is not null)
                ArrayPool<byte>.Shared.Return(_buffer);
        }
    }

    /// <summary>
    /// 从只读句柄 + 文件位置解码一条记录（与 <see cref="ReplayStream"/> 字段解析同构，数据源换成句柄）。
    /// </summary>
    private bool TryReadRecordAt(
        SafeFileHandle handle,
        long position,
        long length,
        long materializeFromOffset,
        long materializeBeforeOffset,
        out ColdRecord record,
        out long nextPosition,
        ColdReadWindow? window = null)
    {
        record = default;
        nextPosition = position;
        if (position + HeaderSize > length)
            return false;

        Span<byte> header = stackalloc byte[HeaderSize];
        var cachedHeader = window is null ? default : window.Slice(position, HeaderSize);
        if (!cachedHeader.IsEmpty)
            cachedHeader.CopyTo(header);
        else if (RandomAccess.Read(handle, header, position) != HeaderSize)
            return false;

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        byte type = header[6];
        int topicLength = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        int metaLength = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        long offsetOrNext = BinaryPrimitives.ReadInt64LittleEndian(header[20..]);
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(header[28..]);

        if (magic != Magic || !IsSupportedVersion(version) || topicLength < 0 || metaLength < 0 || payloadLength < 0)
            throw new InvalidDataException("SonnetMQ segment header is invalid.");
        if (topicLength > MaxNameBytes || metaLength > MaxHeadersBytes || payloadLength > MaxPayloadBytes)
            throw new InvalidDataException("SonnetMQ segment record exceeds configured bounds.");

        long bodyPosition = position + HeaderSize;
        long recordEnd = bodyPosition + topicLength + metaLength + payloadLength;
        if (recordEnd > length)
            return false;

        nextPosition = recordEnd;
        if (type != RecordTypeMessage)
        {
            record = new ColdRecord(type, offsetOrNext, ticks, EmptyHeaders.Instance, []);
            return true;
        }

        // Sparse indexes intentionally land before the requested offset. Those records only need
        // their fixed header to advance to the next file position. The same applies after reaching
        // the resident hot-tail boundary. Avoid reading or allocating their potentially huge bodies.
        if (offsetOrNext < materializeFromOffset || offsetOrNext >= materializeBeforeOffset)
        {
            if (payloadLength > 0)
                Interlocked.Add(ref _coldPayloadBytesSkipped, payloadLength);
            record = new ColdRecord(type, offsetOrNext, ticks, EmptyHeaders.Instance, []);
            return true;
        }

        // 跳过 topic，读 meta + payload。
        if (window is not null && metaLength + payloadLength > 0)
        {
            var body = window.ReadBody(handle, bodyPosition + topicLength, metaLength + payloadLength, length);
            if (!body.IsEmpty)
            {
                IReadOnlyDictionary<string, string> decoded = metaLength == 0 ? EmptyHeaders.Instance : DecodeHeaders(body[..metaLength]);
                record = new ColdRecord(type, offsetOrNext, ticks, decoded, body[metaLength..].ToArray());
                Interlocked.Add(ref _coldPayloadBytesRead, payloadLength);
                return true;
            }
        }

        var headers = EmptyHeaders.Instance as IReadOnlyDictionary<string, string>;
        if (metaLength > 0)
        {
            byte[] metaBytes = ArrayPool<byte>.Shared.Rent(metaLength);
            try
            {
                ReadExactAt(handle, metaBytes.AsSpan(0, metaLength), bodyPosition + topicLength);
                headers = DecodeHeaders(metaBytes.AsSpan(0, metaLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(metaBytes);
            }
        }

        byte[] payload = payloadLength == 0 ? [] : new byte[payloadLength];
        if (payloadLength > 0)
        {
            ReadExactAt(handle, payload, bodyPosition + topicLength + metaLength);
            Interlocked.Add(ref _coldPayloadBytesRead, payloadLength);
        }

        record = new ColdRecord(type, offsetOrNext, ticks, headers, payload);
        return true;
    }

    private static void ReadExactAt(SafeFileHandle handle, Span<byte> destination, long position)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = RandomAccess.Read(handle, destination[read..], position + read);
            if (n == 0)
                throw new InvalidDataException("SonnetMQ segment has a truncated record.");
            read += n;
        }
    }

    private void TrimTopicRetention(TopicState state)
    {
        long cutoff = state.TrimmedBeforeOffset;
        if (_options.RetentionMaxAge is { } maxAge)
        {
            // 按段粒度：丢弃「整段最新记录都已超龄」的非活跃段（与 RetentionMaxBytes 的按段裁剪一致，
            // 也与 Kafka 时间保留一致），无需常驻每条时间戳。系统时钟可能回拨，取整段最大时间戳。
            long threshold = (DateTimeOffset.UtcNow - maxAge).UtcTicks;
            for (int i = 0; i < state.Segments.Count; i++)
            {
                var segment = state.Segments[i];
                if (segment == state.Segments[^1])
                    break; // 活跃段永不按时间裁剪。

                if (!TryGetSegmentNewestTicks(segment, out long newestTicks) || newestTicks >= threshold)
                    break; // 该段仍有未超龄记录 → 之后的段更新，停止。

                cutoff = Math.Max(cutoff, NextSegmentBaseOffset(state, segment));
            }
        }

        if (_options.RetentionMaxBytes is { } maxBytes && maxBytes >= 0)
        {
            long total = state.Segments.Where(static s => File.Exists(s.Path)).Sum(static s => new FileInfo(s.Path).Length);
            foreach (var segment in state.Segments.OrderBy(static s => s.BaseOffset))
            {
                if (total <= maxBytes || segment == state.Segments[^1])
                    break;

                long size = File.Exists(segment.Path) ? new FileInfo(segment.Path).Length : 0;
                total -= size;
                cutoff = Math.Max(cutoff, NextSegmentBaseOffset(state, segment));
            }
        }

        // 容量和时间保留不能覆盖可靠组尚未提交的队首。
        cutoff = Math.Min(cutoff, ReliableRetentionLimit(state));
        if (cutoff > state.TrimmedBeforeOffset)
        {
            byte[] topicBytes = EncodeName(state.Topic, nameof(state.Topic));
            WriteRecord(state, RecordTypeTombstone, topicBytes, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, cutoff, DateTimeOffset.UtcNow.UtcTicks);
            state.ApplyTombstone(cutoff);
            DeleteRetiredSegments(state);
        }
    }

    /// <summary>顺序扫描一个段，返回其消息记录的最大 ticks。段无消息记录返回 false。</summary>
    private bool TryGetSegmentNewestTicks(SegmentState segment, out long newestTicks)
    {
        newestTicks = 0;
        if (!File.Exists(segment.Path))
            return false;

        using var lease = _handleCache.Acquire(segment.Path);
        SafeFileHandle handle = lease.Handle;
        long length = RandomAccess.GetLength(handle);
        long position = 0;
        bool any = false;
        while (TryReadRecordAt(
            handle,
            position,
            length,
            long.MaxValue,
            long.MaxValue,
            out var record,
            out long nextPosition))
        {
            position = nextPosition;
            if (record.Type == RecordTypeMessage)
            {
                newestTicks = Math.Max(newestTicks, record.Ticks);
                any = true;
            }
        }

        return any;
    }

    private void TrimAcknowledgedMessages(TopicState state, bool force)
    {
        if (!_options.TrimAcknowledgedMessages || state.ConsumerOffsets.Count == 0)
            return;

        long cutoff = state.ConsumerOffsets.Values.Min();
        cutoff = Math.Min(cutoff, state.NextOffset);
        if (cutoff <= state.TrimmedBeforeOffset)
            return;

        long minDelta = Math.Max(1, _options.AckRetentionMinOffsetDelta);
        if (!force && cutoff - state.TrimmedBeforeOffset < minDelta)
            return;

        byte[] topicBytes = EncodeName(state.Topic, nameof(state.Topic));
        WriteRecord(state, RecordTypeTombstone, topicBytes, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, cutoff, DateTimeOffset.UtcNow.UtcTicks);
        state.ApplyTombstone(cutoff);
        DeleteRetiredSegments(state);
    }

    private static long NextSegmentBaseOffset(TopicState state, SegmentState segment)
    {
        int index = state.Segments.IndexOf(segment);
        if (index >= 0 && index + 1 < state.Segments.Count)
            return state.Segments[index + 1].BaseOffset;
        return state.NextOffset;
    }

    private void DeleteRetiredSegments(TopicState state)
    {
        if (_options.OpenMode == SonnetMqOpenMode.SingleFile || state.Segments.Count < 2
            || state.Segments[1].BaseOffset > state.TrimmedBeforeOffset)
            return;

        // 旧段可能包含某个静默组唯一的注册/确认记录。以各组原有记录类型把当前位点
        // 追加到保留段，并在删段前完成同步。中途打断时旧段仍可用于重放。
        byte[] topic = EncodeName(state.Topic, nameof(state.Topic));
        // 保持与 tombstone 在同一段，避免记录组位点时再次滚段并回收刚写入的 tombstone。
        foreach (var pair in state.ConsumerOffsets)
        {
            if (state.ReliableOffsets.ContainsKey(pair.Key))
            {
                WriteReliableControl(state, pair.Key, pair.Value, checkpoint: true);
                continue;
            }
            WriteRecordAt(state, RecordTypeAck, topic, EncodeName(pair.Key, nameof(state.ConsumerOffsets)),
                ReadOnlySpan<byte>.Empty, pair.Value, DateTimeOffset.UtcNow.UtcTicks, flush: false, allowRoll: false);
        }
        state.Writer!.Flush(flushToDisk: true);
        SonnetDB.Wal.DirectoryFsync.FlushRequired(TopicDirectory(state.Topic));

        int firstKept = FindSegmentIndexAtCutoff(state);
        for (int i = firstKept - 1; i >= 0; i--)
        {
            var segment = state.Segments[i];
            _handleCache.Invalidate(segment.Path);
            try { File.Delete(segment.Path); } catch (IOException) { continue; }
            DeleteRetiredSummary(state.Topic, segment.BaseOffset);
            state.Segments.RemoveAt(i);
            state.RemoveSegmentIndexEntries(segment.BaseOffset);
        }
    }

    private static int FindSegmentIndexAtCutoff(TopicState state)
    {
        int index = 1;
        while (index + 1 < state.Segments.Count && state.Segments[index + 1].BaseOffset <= state.TrimmedBeforeOffset)
            index++;
        return index;
    }

    private TopicState GetOrCreateTopic(string topic)
    {
        if (_topics.TryGetValue(topic, out TopicState? existing))
            return existing;

        _snapshotGate.EnterReadLock();
        try
        {
            return _topics.GetOrAdd(topic, static (t, self) => new TopicState(t, self._singleFileLock ?? new object()), this);
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    private void RetentionWorkerLoop()
    {
        var token = _retentionCts?.Token ?? CancellationToken.None;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (token.WaitHandle.WaitOne(_options.RetentionInterval))
                    break;
                TrimRetention();
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (IOException)
            {
                // 下一轮继续尝试。Retention 是后台清理，不影响 publish/ack 主路径。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上，保留给宿主诊断权限问题。
            }
        }
    }

    private void StartRetentionWorkerIfNeeded()
    {
        if (_options.OpenMode != SonnetMqOpenMode.Directory || _options.RetentionInterval <= TimeSpan.Zero)
            return;

        _retentionCts = new CancellationTokenSource();
        _retentionWorker = new Thread(RetentionWorkerLoop)
        {
            IsBackground = true,
            Name = "SonnetMQ RetentionWorker",
        };
        _retentionWorker.Start();
    }

    private string TopicDirectory(string topic)
        => Path.Combine(RootDirectory, EncodeTopicDirectory(topic));

    private string SegmentPath(string topic, long baseOffset)
        => Path.Combine(TopicDirectory(topic), baseOffset.ToString("D" + SegmentFileNameWidth, System.Globalization.CultureInfo.InvariantCulture) + ".smqseg");

    private static IEnumerable<string> EnumerateSegmentPaths(string topicDirectory)
        => Directory.EnumerateFiles(topicDirectory, "*.smqseg").Order(StringComparer.Ordinal);

    private static long ParseSegmentBaseOffset(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return long.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value)
            ? value
            : 0L;
    }

    private static FileStream OpenLogStream(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: 128 * 1024,
            FileOptions.SequentialScan);
    }

    private static string EncodeTopicDirectory(string topic)
        => Convert.ToHexString(Encoding.UTF8.GetBytes(topic));

    private static bool TryDecodeTopicDirectory(string directoryName, out string topic)
    {
        topic = string.Empty;
        if (directoryName.Length == 0 || directoryName.Length > MaxNameBytes * 2)
            return false;

        Span<byte> bytes = stackalloc byte[MaxNameBytes];
        if (Convert.FromHexString(directoryName, bytes, out _, out int bytesWritten) != OperationStatus.Done)
            return false;

        topic = Encoding.UTF8.GetString(bytes[..bytesWritten]);
        try
        {
            ValidateTopic(topic);
            return true;
        }
        catch (ArgumentException)
        {
            topic = string.Empty;
            return false;
        }
    }

    private static byte[] EncodeName(string value, string parameterName)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length == 0 || bytes.Length > MaxNameBytes)
            throw new ArgumentOutOfRangeException(parameterName, value, "名称 UTF-8 编码长度必须位于 1 到 512 字节之间。");
        return bytes;
    }

    private static byte[] EncodeHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
            return [];

        // MQ6：免 StringBuilder + LINQ OrderBy + 逐值 Convert.ToBase64String。
        var pairs = new KeyValuePair<string, string>[headers.Count];
        int n = 0;
        foreach (var pair in headers)
            pairs[n++] = pair;
        Array.Sort(pairs, static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        var writer = new ArrayBufferWriter<byte>();
        foreach (var pair in pairs)
        {
            ValidateHeaderName(pair.Key);
            WriteUtf8(writer, pair.Key);
            writer.GetSpan(1)[0] = (byte)'=';
            writer.Advance(1);
            WriteBase64Utf8(writer, pair.Value ?? string.Empty);
            writer.GetSpan(1)[0] = (byte)'\n';
            writer.Advance(1);
        }

        if (writer.WrittenCount > MaxHeadersBytes)
            throw new ArgumentOutOfRangeException(nameof(headers), "消息头总长度超过 SonnetMQ 当前上限。");
        return writer.WrittenSpan.ToArray();
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> writer, string value)
    {
        if (value.Length == 0)
            return;
        var span = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(value.Length));
        writer.Advance(Encoding.UTF8.GetBytes(value, span));
    }

    private static void WriteBase64Utf8(ArrayBufferWriter<byte> writer, string value)
    {
        if (value.Length == 0)
            return;

        byte[] rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(value.Length));
        try
        {
            int utf8Len = Encoding.UTF8.GetBytes(value, rented);
            var span = writer.GetSpan(Base64.GetMaxEncodedToUtf8Length(utf8Len));
            Base64.EncodeToUtf8(rented.AsSpan(0, utf8Len), span, out _, out int written);
            writer.Advance(written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static Dictionary<string, string> DecodeHeaders(ReadOnlySpan<byte> bytes)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bytes.IsEmpty)
            return result;

        string text = Encoding.UTF8.GetString(bytes);
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = line.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0)
                throw new InvalidDataException("SonnetMQ message headers are invalid.");

            string key = line[..idx];
            string value = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + 1)..]));
            result[key] = value;
        }
        return result;
    }

    /// <summary>跨段复用顺序窗口，按物理位置读取记录头和控制记录。大消息只跳过正文，不按正文长度分配。</summary>
    private sealed class SegmentReplayReader : IDisposable
    {
        private readonly ColdReadWindow _window = new(256 * 1024);
        private bool _shortRead;
        private SafeFileHandle _handle = null!;
        private byte[] _expectedTopic = [];
        private byte[]? _bytes;
        private char[]? _chars;

        internal long Length { get; private set; }

        /// <summary>句柄由调用方持有，仅在当前文件的重放范围内使用。</summary>
        internal void BeginSegment(FileStream stream, byte[] expectedTopic)
        {
            _window.Reset();
            _shortRead = true;
            _handle = stream.SafeFileHandle;
            Length = stream.Length;
            _expectedTopic = expectedTopic;
        }

        internal void Read(long position, Span<byte> destination)
        {
            if (destination.IsEmpty)
                return;
            var bytes = _window.ReadBody(_handle, position, destination.Length, Length, _shortRead);
            if (bytes.IsEmpty)
                ReadExactAt(_handle, destination, position);
            else
                bytes.CopyTo(destination);
        }

        /// <summary>按段校验主题，验证全部头部编码，只物化去重索引需要的有效消息 ID。</summary>
        internal string? ReadMessageId(long position, int topicLength, int length, int payloadLength, bool takeMessageId)
        {
            // 主题和头部的合计上限小于预读窗口，跨窗口时从当前主题起点重新读取。
            // 连续大消息仅需头部附近的数据，不在每条消息体中预读整个窗口。
            _shortRead = payloadLength >= 4096;
            var metadata = _window.ReadBody(_handle, position, topicLength + length, Length, _shortRead);
            if (!metadata[..topicLength].SequenceEqual(_expectedTopic))
                throw new InvalidDataException("SonnetMQ 消息主题与段目录不匹配。");
            if (length == 0)
                return null;

            var bytes = (_bytes ??= ArrayPool<byte>.Shared.Rent(MaxHeadersBytes)).AsSpan(0, length);
            var chars = (_chars ??= ArrayPool<char>.Shared.Rent(MaxHeadersBytes)).AsSpan();
            ReadOnlySpan<char> text = chars[..Encoding.UTF8.GetChars(metadata[topicLength..], chars)];
            int idLength = 0;
            // 同名头部最后一次出现生效。单独保留 ID 字节，供后续头部共享解码缓冲。
            Span<byte> idBuffer = stackalloc byte[MaxMessageIdBytes];
            foreach (Range range in text.Split('\n'))
            {
                ReadOnlySpan<char> line = text[range];
                if (line.IsEmpty)
                    continue;
                int separator = line.IndexOf('=');
                if (separator <= 0)
                    throw new InvalidDataException("SonnetMQ message headers are invalid.");
                if (!Convert.TryFromBase64Chars(line[(separator + 1)..], bytes, out int valueLength))
                    throw new FormatException("SonnetMQ message header value is not valid Base64.");

                if (takeMessageId && line[..separator].SequenceEqual(MessageIdHeader))
                {
                    // 保留 UTF-8 解码的替换语义。截断、超限或空值仍会覆盖前一个同名头部。
                    idLength = 0;
                    if (valueLength <= MaxMessageIdBytes)
                    {
                        bytes[..valueLength].CopyTo(idBuffer);
                        idLength = valueLength;
                    }
                }
            }

            if (idLength == 0)
                return null;
            string value = Encoding.UTF8.GetString(idBuffer[..idLength]);
            return string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) > MaxMessageIdBytes
                ? null
                : value;
        }

        public void Dispose()
        {
            _window.Dispose();
            if (_bytes is not null)
                ArrayPool<byte>.Shared.Return(_bytes);
            if (_chars is not null)
                ArrayPool<char>.Shared.Return(_chars);
        }
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = stream.Read(destination[read..]);
            if (n == 0)
            {
                if (read == 0)
                    return false;
                throw new InvalidDataException("SonnetMQ log has a truncated tail.");
            }
            read += n;
        }
        return true;
    }

    private static void ReadExactOrThrow(Stream stream, Span<byte> destination)
    {
        if (!TryReadExact(stream, destination))
            throw new InvalidDataException("SonnetMQ log has a truncated record.");
    }

    private static void ValidateTopic(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ValidateNameChars(topic, nameof(topic));
    }

    private static void ValidateConsumerGroup(string consumerGroup)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        ValidateNameChars(consumerGroup, nameof(consumerGroup));
    }

    private static void ValidateHeaderName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateNameChars(name, nameof(name));
    }

    private static void ValidateNameChars(string value, string parameterName)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            bool valid =
                ch is >= 'a' and <= 'z' ||
                ch is >= 'A' and <= 'Z' ||
                ch is >= '0' and <= '9' ||
                ch is '_' or '-' or '.';
            if (!valid)
                throw new ArgumentException("名称仅允许 ASCII 字母、数字、下划线、连字符与点。", parameterName);
        }
    }

    private void EnsureNotDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class TopicState : IDisposable
    {
        public TopicState(string topic, object syncRoot)
        {
            Topic = topic;
            SyncRoot = syncRoot;
        }

        /// <summary>
        /// 该 topic 的写/读串行化锁。目录模式下每个 topic 独占一把；单文件模式下所有 topic 共享同一把（共用底层流）。
        /// </summary>
        public object SyncRoot { get; }

        /// <summary>
        /// 组提交 leader 选举锁。同一时刻只有一个 leader 执行刷盘。锁序固定为 <see cref="FlushRoot"/>（外）→
        /// <see cref="SyncRoot"/>（内）：leader 仅在真正调用 <c>Flush</c> 的瞬间再取 <see cref="SyncRoot"/>，
        /// 序列化于写入者（FileStream 非线程安全）；写入者只取 <see cref="SyncRoot"/>，不涉及 <see cref="FlushRoot"/>。
        /// </summary>
        public object FlushRoot { get; } = new();

        /// <summary>已追加（延迟刷盘）的记录序号，SyncRoot 保护，单调递增。</summary>
        public long AppendedSeq;

        /// <summary>已刷盘到所配置持久层的最高 <see cref="AppendedSeq"/>，SyncRoot 保护。</summary>
        public long FlushedSeq;

        /// <summary>
        /// 推送订阅唤醒信号（#236）。惰性创建：仅在有等待者时才有实例；发布后 <see cref="Pulse"/> 取出并置空、
        /// <c>TrySetResult</c> 唤醒全部等待者。无订阅者时热路径只做一次 volatile 读，零分配。
        /// </summary>
        private TaskCompletionSource? _pulse;

        /// <summary>已故障（store 释放）；在 <see cref="SyncRoot"/> 内置位与读取，供等待者判定不再挂起。</summary>
        public bool Faulted { get; private set; }

        /// <summary>取得（惰性创建）当前 pulse 的 <see cref="Task"/>。必须在持有 <see cref="SyncRoot"/> 时调用。</summary>
        public TaskCompletionSource GetOrCreatePulse()
            => _pulse ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>唤醒全部等待者（若有）。在 <see cref="SyncRoot"/> 外调用，避免被唤醒者立刻回来争锁。</summary>
        public void Pulse()
            => Interlocked.Exchange(ref _pulse, null)?.TrySetResult();

        /// <summary>
        /// 使全部等待者故障退出（store 释放时调用）。必须在持有 <see cref="SyncRoot"/> 时调用：
        /// 与等待者的「检查条件 + 创建 pulse」串行化，杜绝故障后新建 pulse 永不完成的丢唤醒。
        /// </summary>
        public void FaultWaiters(Exception error)
        {
            Faulted = true;
            Interlocked.Exchange(ref _pulse, null)?.TrySetException(error);
        }

        public string Topic { get; }

        /// <summary>常驻内存的「热尾部」——最近发布、尚未因超 <c>HotTailMaxBytes</c> 被驱逐的消息，按 offset 升序。</summary>
        private readonly List<StoredMessage?> _messages = [];
        private int _messageHead;

        public int HotMessageCount => _messages.Count - _messageHead;

        public StoredMessage GetHotMessage(int index) => _messages[_messageHead + index]!;

        public Dictionary<string, long> ConsumerOffsets { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> ReliableOffsets { get; } = new(StringComparer.Ordinal);
        public bool ReliableWriteFailed { get; set; }
        public FileStream? LastReliableSyncWriter { get; set; }

        private readonly Dictionary<string, long> _messageIds = new(StringComparer.Ordinal);
        private readonly Queue<(string MessageId, long Offset)> _messageIdOrder = new();
        private bool _messageIdsOutOfOrder;
        private OffsetIndexEntry? _nextColdPosition;

        private readonly Dictionary<string, GroupDeliveryAttempts> _deliveryAttempts = new(StringComparer.Ordinal);
        private long _deadLetterCount;
        private string? _lastDiscardReason;

        public List<SegmentState> Segments { get; } = [];

        public FileStream? Writer { get; set; }

        public long NextOffset { get; private set; }

        public long TrimmedBeforeOffset { get; private set; }

        /// <summary>热尾内第一条消息的 offset；&lt; 此 offset 的消息已被驱逐、需冷读。等于 <see cref="NextOffset"/> 表示热尾为空。</summary>
        public long HotTailStartOffset { get; private set; }

        private long _residentPayloadBytes;
        private readonly List<OffsetIndexEntry> _offsetIndex = [];

        public void AddSegment(SegmentState segment)
        {
            if (Segments.Count == 0 || Segments[^1].BaseOffset < segment.BaseOffset)
            {
                Segments.Add(segment);
                return;
            }
            if (!Segments.Any(s => string.Equals(s.Path, segment.Path, StringComparison.Ordinal)))
                Segments.Add(segment);
            Segments.Sort(static (a, b) => a.BaseOffset.CompareTo(b.BaseOffset));
        }

        public void Append(
            StoredMessage message,
            RecordLocation location,
            int offsetIndexStride,
            long hotTailMaxBytes,
            int messageIdWindow)
        {
            if (message.Offset < TrimmedBeforeOffset)
            {
                if (message.Offset >= NextOffset)
                    NextOffset = message.Offset + 1;
                return;
            }

            AddOffsetAnchor(message.Offset, location, offsetIndexStride);

            if (HotMessageCount == 0)
                HotTailStartOffset = message.Offset;

            _messages.Add(message);
            if (messageIdWindow > 0 && SonnetMqStore.TryGetMessageId(message.Headers, out string? messageId))
                RegisterMessageId(messageId!, message.Offset, messageIdWindow);
            _residentPayloadBytes += message.Payload.Length;
            if (message.Offset >= NextOffset)
                NextOffset = message.Offset + 1;

            EvictHotTailIfNeeded(hotTailMaxBytes);
        }

        public bool TryGetMessageId(string messageId, out long offset)
            => _messageIds.TryGetValue(messageId, out offset);

        public void ReplayColdMessage(long offset, RecordLocation location, int stride, int messageIdWindow, string? messageId)
        {
            if (offset >= TrimmedBeforeOffset)
            {
                AddOffsetAnchor(offset, location, stride);
                if (messageId is not null)
                    RegisterMessageId(messageId, offset, messageIdWindow);
            }
            if (offset >= NextOffset)
                NextOffset = offset + 1;
            HotTailStartOffset = NextOffset;
        }

        private void AddOffsetAnchor(long offset, RecordLocation location, int stride)
        {
            // 单文件与 legacy 记录没有段地址。目录段每个首条消息和固定间隔消息均可做冷读锚点。
            if (location.SegmentBaseOffset >= 0
                && (_offsetIndex.Count == 0 || offset % stride == 0
                    || _offsetIndex[^1].SegmentBaseOffset != location.SegmentBaseOffset))
                _offsetIndex.Add(new OffsetIndexEntry(offset, location.SegmentBaseOffset, location.FilePosition));
        }

        private void RegisterMessageId(string messageId, long offset, int messageIdWindow)
        {
            // 追加和重放均在更新 NextOffset 之前登记。混合日志出现倒序时沿用全量核对。
            _messageIdsOutOfOrder |= offset < NextOffset;
            _messageIds[messageId] = offset;
            _messageIdOrder.Enqueue((messageId, offset));
            while (_messageIdOrder.Count > messageIdWindow)
            {
                var expired = _messageIdOrder.Dequeue();
                if (_messageIds.TryGetValue(expired.MessageId, out long current)
                    && current == expired.Offset)
                    _messageIds.Remove(expired.MessageId);
            }
        }

        private void RemoveMessageIdsBefore(long beforeOffset)
        {
            if (_messageIdOrder.Count == 0)
                return;

            if (!_messageIdsOutOfOrder)
            {
                while (_messageIdOrder.TryPeek(out var entry) && entry.Offset < beforeOffset)
                {
                    _messageIdOrder.Dequeue();
                    if (_messageIds.TryGetValue(entry.MessageId, out long current) && current == entry.Offset)
                        _messageIds.Remove(entry.MessageId);
                }
                return;
            }

            // Rebuild rather than assuming queue ordering: replay can combine legacy and
            // segmented logs, so retain every queue entry at or after the cutoff first.
            var retained = new Queue<(string MessageId, long Offset)>(_messageIdOrder.Count);
            foreach (var entry in _messageIdOrder)
            {
                if (entry.Offset >= beforeOffset)
                    retained.Enqueue(entry);
            }

            foreach (var pair in _messageIds.Where(pair => pair.Value < beforeOffset).ToArray())
                _messageIds.Remove(pair.Key);

            _messageIdOrder.Clear();
            foreach (var entry in retained)
                _messageIdOrder.Enqueue(entry);
        }

        /// <summary>
        /// 热尾 payload 超上限时从头部驱逐最老消息；始终至少保留最后一条（保证 keeping-up 消费者热路径）。
        /// 不可冷读的消息（legacy 日志来源，无段位置）被钉住不驱逐——驱逐它们将导致不可达。
        /// </summary>
        private void EvictHotTailIfNeeded(long hotTailMaxBytes)
        {
            if (_residentPayloadBytes <= hotTailMaxBytes)
                return;

            int evict = 0;
            while (evict < HotMessageCount - 1
                && _residentPayloadBytes > hotTailMaxBytes
                && GetHotMessage(evict).ColdReadable)
            {
                _residentPayloadBytes -= GetHotMessage(evict).Payload.Length;
                evict++;
            }

            if (evict == 0)
                return;

            RemoveHotPrefix(evict);
            HotTailStartOffset = GetHotMessage(0).Offset;
        }

        private void RemoveHotPrefix(int count)
        {
            int oldHead = _messageHead;
            _messageHead += count;
            // 先推进逻辑起点。空槽达到剩余消息数后再整体移动，将复制成本分摊到已移除的消息。
            if (_messageHead >= HotMessageCount)
            {
                _messages.RemoveRange(0, _messageHead);
                _messageHead = 0;
            }
            else
            {
                CollectionsMarshal.AsSpan(_messages).Slice(oldHead, count).Clear();
            }
        }

        public void ApplyTombstone(long beforeOffset)
        {
            if (beforeOffset <= TrimmedBeforeOffset)
                return;

            long removedBytes = 0;
            int keptFrom = HotMessageCount;
            for (int i = 0; i < HotMessageCount; i++)
            {
                StoredMessage message = GetHotMessage(i);
                if (message.Offset >= beforeOffset)
                {
                    keptFrom = i;
                    break;
                }
                removedBytes += message.Payload.Length;
            }

            TrimmedBeforeOffset = beforeOffset;
            // 原消息段可能已被回收，剩下的日志只有 tombstone 和组位点。
            NextOffset = Math.Max(NextOffset, beforeOffset);
            foreach (string group in _deliveryAttempts.Keys.ToArray())
                ClearDeliveryAttempts(group, beforeOffset);
            if (keptFrom > 0)
            {
                RemoveHotPrefix(keptFrom);
                _residentPayloadBytes -= removedBytes;
            }
            HotTailStartOffset = HotMessageCount > 0 ? GetHotMessage(0).Offset : NextOffset;

            // Retention makes offsets below the cutoff permanently unreadable. A dedup hit
            // for one of those IDs would return a stale offset that can no longer be pulled.
            RemoveMessageIdsBefore(beforeOffset);

            // 位置索引条目按「所属段被删除」清理（见 RemoveSegmentIndexEntries），此处不按 offset 删——
            // 稀疏采样下 cutoff 之上第一条冷消息可能仍需 cutoff 之下最近的锚点向前扫描定位。
            foreach (var pair in ConsumerOffsets.ToArray())
                ConsumerOffsets[pair.Key] = Math.Max(pair.Value, beforeOffset);
        }

        /// <summary>段被物理删除后清理其全部位置索引锚点（其 offset 均已 &lt; TrimmedBeforeOffset，不再可达）。</summary>
        public void RemoveSegmentIndexEntries(long segmentBaseOffset)
        {
            if (_nextColdPosition?.SegmentBaseOffset == segmentBaseOffset)
                _nextColdPosition = null;
            _offsetIndex.RemoveAll(e => e.SegmentBaseOffset == segmentBaseOffset);
        }

        // 每个主题只记最后一次批拉的下一字节位置。无消费组状态，不参与确认或持久化。
        public void RememberColdPosition(long offset, long segment, long position)
            => _nextColdPosition = new OffsetIndexEntry(offset, segment, position);

        /// <summary>目标 offset 是否命中常驻热尾（无需冷读）。</summary>
        public bool IsHot(long offset) => HotMessageCount > 0 && offset >= HotTailStartOffset;

        public int FindFirstIndexAtOrAfter(long offset)
        {
            // 热尾按 offset 升序，直接二分（热尾窗口内不再依赖稀疏索引）。
            int lo = 0;
            int hi = HotMessageCount;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) / 2);
                if (GetHotMessage(mid).Offset < offset)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        /// <summary>取不晚于目标的最近锚点。目标早于全部保留锚点时，从首个锚点开始。</summary>
        public bool TryGetColdAnchor(long targetOffset, out OffsetIndexEntry anchor)
        {
            if (_nextColdPosition is { } cursor && cursor.Offset == targetOffset)
            {
                anchor = cursor;
                return true;
            }
            anchor = default;
            int left = 0;
            int right = _offsetIndex.Count - 1;
            int found = -1;
            while (left <= right)
            {
                int middle = left + ((right - left) / 2);
                if (_offsetIndex[middle].Offset <= targetOffset)
                {
                    found = middle;
                    left = middle + 1;
                }
                else
                {
                    right = middle - 1;
                }
            }

            if (_offsetIndex.Count == 0)
                return false;

            anchor = _offsetIndex[Math.Max(0, found)];
            return true;
        }

        public long GetConsumerOffset(string consumerGroup)
            => ConsumerOffsets.TryGetValue(consumerGroup, out long offset) ? Math.Max(offset, TrimmedBeforeOffset) : TrimmedBeforeOffset;

        public void SetConsumerOffset(string consumerGroup, long nextOffset)
        {
            ConsumerOffsets[consumerGroup] = Math.Max(Math.Max(nextOffset, TrimmedBeforeOffset), GetConsumerOffset(consumerGroup));
        }

        public void ResetConsumerOffset(string consumerGroup, long nextOffset)
        {
            ConsumerOffsets[consumerGroup] = Math.Clamp(nextOffset, TrimmedBeforeOffset, NextOffset);
        }

        public int IncrementDeliveryAttempt(string consumerGroup, long offset, string? reason)
        {
            // 首次 NACK 本身也是持久化的组登记。否则其它组 ACK 会越过该组的待重投位置。
            ConsumerOffsets.TryAdd(consumerGroup, Math.Max(offset, TrimmedBeforeOffset));
            if (!_deliveryAttempts.TryGetValue(consumerGroup, out var attempts))
                _deliveryAttempts[consumerGroup] = attempts = new GroupDeliveryAttempts();
            return attempts.Increment(offset, reason);
        }

        public void ClearDeliveryAttempts(string consumerGroup, long nextOffset)
        {
            if (!_deliveryAttempts.TryGetValue(consumerGroup, out var attempts))
                return;
            attempts.ClearBefore(nextOffset);
            if (attempts.Count == 0)
                _deliveryAttempts.Remove(consumerGroup);
        }

        public bool HasDeliveryAttempts(string consumerGroup) => _deliveryAttempts.ContainsKey(consumerGroup);

        public int GetDeliveryAttempt(string consumerGroup, long offset)
            => _deliveryAttempts.TryGetValue(consumerGroup, out var attempts)
                ? attempts.Get(offset).Count : 0;

        public string? GetDeliveryReason(string consumerGroup, long offset)
            => _deliveryAttempts.TryGetValue(consumerGroup, out var attempts)
                ? attempts.Get(offset).Reason : null;

        public void MarkDeadLettered(string? reason)
        {
            _deadLetterCount++;
            _lastDiscardReason = reason;
        }

        public SonnetMqTopicDiagnostics SnapshotDiagnostics()
        {
            var lag = new Dictionary<string, long>(ConsumerOffsets.Count, StringComparer.Ordinal);
            foreach (var pair in ConsumerOffsets)
                lag[pair.Key] = Math.Max(0, NextOffset - Math.Max(pair.Value, TrimmedBeforeOffset));
            long pending = _deliveryAttempts.Values.Sum(static attempts => (long)attempts.Count);
            return new SonnetMqTopicDiagnostics(
                Topic,
                NextOffset,
                TrimmedBeforeOffset,
                lag,
                pending,
                _deadLetterCount,
                _lastDiscardReason);
        }

        public void Dispose()
        {
            Writer?.Dispose();
        }
    }

    private sealed record PreparedPublish(
        byte[] Payload,
        byte[] HeadersBytes,
        IReadOnlyDictionary<string, string> Headers);

    private sealed record SegmentState(string Path, long BaseOffset);

    private readonly record struct OffsetIndexEntry(long Offset, long SegmentBaseOffset, long FilePosition);

    private readonly record struct RecordLocation(long SegmentBaseOffset, long FilePosition);

    private readonly record struct ColdRecord(
        byte Type,
        long Offset,
        long Ticks,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Payload);

    private readonly record struct DeliveryAttempt(int Count, string? Reason);

    // 通常每组只有一个失败位点。回退位点时仍可能同时保留多个重试记录，此时按 offset 清理前缀。
    private sealed class GroupDeliveryAttempts
    {
        private long _singleOffset;
        private DeliveryAttempt _singleAttempt;
        private Dictionary<long, DeliveryAttempt>? _multiple;
        private PriorityQueue<long, long>? _pendingOffsets;

        public int Count => _multiple?.Count ?? (_singleAttempt.Count == 0 ? 0 : 1);

        public DeliveryAttempt Get(long offset)
            => _multiple is { } multiple
                ? multiple.GetValueOrDefault(offset)
                : offset == _singleOffset ? _singleAttempt : default;

        public int Increment(long offset, string? reason)
        {
            if (_multiple is null)
            {
                if (_singleAttempt.Count == 0 || offset == _singleOffset)
                {
                    _singleOffset = offset;
                    _singleAttempt = IncrementAttempt(_singleAttempt, reason);
                    return _singleAttempt.Count;
                }

                DeliveryAttempt added = IncrementAttempt(default, reason);
                var multiple = new Dictionary<long, DeliveryAttempt>(2)
                {
                    [_singleOffset] = _singleAttempt,
                    [offset] = added,
                };
                var pending = new PriorityQueue<long, long>(2);
                pending.Enqueue(_singleOffset, _singleOffset);
                pending.Enqueue(offset, offset);

                _multiple = multiple;
                _pendingOffsets = pending;
                _singleAttempt = default;
                return added.Count;
            }

            DeliveryAttempt previous = _multiple.GetValueOrDefault(offset);
            DeliveryAttempt current = IncrementAttempt(previous, reason);
            if (previous.Count == 0)
            {
                // 两个容器都预留成功后再插入，分配失败时已有位点仍能查询和清理。
                int capacity = checked(_multiple.Count + 1);
                var pending = _pendingOffsets!;
                _multiple.EnsureCapacity(capacity);
                pending.EnsureCapacity(capacity);
                pending.Enqueue(offset, offset);
            }
            _multiple[offset] = current;
            return current.Count;
        }

        public void ClearBefore(long nextOffset)
        {
            if (_multiple is not { } multiple)
            {
                if (_singleOffset < nextOffset)
                    _singleAttempt = default;
                return;
            }

            var pending = _pendingOffsets!;
            while (pending.TryPeek(out long offset, out _) && offset < nextOffset)
            {
                pending.Dequeue();
                multiple.Remove(offset);
            }

            // 丢弃已经缩减的多位点容器，避免保留其历史容量。
            if (multiple.Count <= 1)
            {
                if (pending.TryPeek(out _singleOffset, out _))
                    _singleAttempt = multiple[_singleOffset];
                _multiple = null;
                _pendingOffsets = null;
            }
        }

        private static DeliveryAttempt IncrementAttempt(DeliveryAttempt previous, string? reason)
            => new(checked(previous.Count + 1), reason ?? previous.Reason);
    }

    /// <summary>
    /// 主题之间共享空闲只读段句柄 LRU。同一主题的读取和删段持有同一把主题锁。
    /// 借出的句柄移出 LRU，避免其它主题的淘汰操作关闭读取中的句柄。
    /// </summary>
    private sealed class SegmentHandleCache : IDisposable
    {
        private readonly int _capacity;
        private readonly object _sync = new();
        private readonly LinkedList<string> _lru = new();
        private readonly Dictionary<string, Lease> _entries = new(StringComparer.Ordinal);
        private bool _disposed;

        public SegmentHandleCache(int capacity) => _capacity = capacity;

        /// <summary>仅由读取段的调用方持有，离开当前段时归还。</summary>
        public readonly record struct Lease(SegmentHandleCache Owner, LinkedListNode<string> Node, SafeFileHandle Handle) : IDisposable
        {
            /// <summary>让空闲句柄重新参与缓存淘汰。</summary>
            public void Dispose() => Owner.Return(this);
        }

        public Lease Acquire(string path)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.Remove(path, out var existing))
                {
                    _lru.Remove(existing.Node);
                    return existing;
                }
            }

            return new Lease(this, new LinkedListNode<string>(path),
                File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        }

        private void Return(Lease lease)
        {
            lock (_sync)
            {
                if (_disposed || !_entries.TryAdd(lease.Node.Value, lease))
                {
                    lease.Handle.Dispose();
                    return;
                }
                _lru.AddFirst(lease.Node);
                EvictIfNeeded();
            }
        }

        public void Invalidate(string path)
        {
            lock (_sync)
            {
                if (_entries.Remove(path, out var entry))
                {
                    _lru.Remove(entry.Node);
                    entry.Handle.Dispose();
                }
            }
        }

        private void EvictIfNeeded()
        {
            while (_entries.Count > _capacity && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                if (_entries.Remove(last.Value, out var entry))
                    entry.Handle.Dispose();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                foreach (var entry in _entries.Values)
                    entry.Handle.Dispose();
                _entries.Clear();
                _lru.Clear();
            }
        }
    }

    private sealed record StoredMessage(
        string Topic,
        long Offset,
        DateTimeOffset TimestampUtc,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Payload,
        bool ColdReadable);

    private sealed class EmptyHeaders : IReadOnlyDictionary<string, string>
    {
        public static readonly EmptyHeaders Instance = new();

        private EmptyHeaders() { }

        public IEnumerable<string> Keys => [];

        public IEnumerable<string> Values => [];

        public int Count => 0;

        public string this[string key] => throw new KeyNotFoundException();

        public bool ContainsKey(string key) => false;

        public bool TryGetValue(string key, out string value)
        {
            value = string.Empty;
            return false;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
            => Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
