using System.Security.Cryptography;
using System.Text;
using SonnetDB.Wal;

namespace SonnetMQ;

public sealed partial class SonnetMqStore
{
    // 组名仅允许 ASCII，额外的无效 UTF-8 字节标出可靠控制事件，防止类型位损坏后被误作普通 ACK/NACK。
    private const byte ReliableMetaTag = 0xFF;

    // 单文件模式的所有主题共用一个写流，遇到提交状态未知时不能在其后继续追加。
    private bool _singleFileReliableWriteFailed;

    /// <summary>仅由服务端在核对消费凭证后启用。要求原组已登记，且在同一把主题锁内精确匹配原位点。</summary>
    internal long EnableReliableConsumer(string topic, string consumerGroup, long expectedNextOffset)
        => CommitReliablePosition(topic, consumerGroup, expectedNextOffset, null);

    /// <summary>查询该主题及组是否已持久化为可靠消费组。不会创建组或主题。</summary>
    internal bool IsReliableConsumer(string topic, string consumerGroup)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ValidateConsumerGroup(consumerGroup);
        if (!_topics.TryGetValue(topic, out var state))
            return false;
        lock (state.SyncRoot)
        {
            CheckReliableWriteHealth(state);
            return state.ReliableOffsets.ContainsKey(consumerGroup);
        }
    }

    /// <summary>
    /// 仅供验证了服务端连续完成凭证的收件箱调用。起点为原队首，终点为已完成的最后一个位点（含）。
    /// 不接受客户端直接提供的完成声明，不裁剪越界参数，重复请求须先核验实际位点。
    /// </summary>
    internal long AckReliable(string topic, string consumerGroup, long expectedNextOffset, long offset)
        => CommitReliablePosition(topic, consumerGroup, expectedNextOffset, offset);

    /// <summary>使用与普通确认、拒绝、位点重置、保留及快照相同的串行化边界。</summary>
    private long CommitReliablePosition(string topic, string consumerGroup, long expectedNextOffset, long? offset)
    {
        EnsureNotDisposed();
        ValidateTopic(topic);
        ValidateConsumerGroup(consumerGroup);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedNextOffset);
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            if (!_topics.TryGetValue(topic, out var state))
                throw new InvalidOperationException("可靠消费要求已登记的主题和消费组。");
            lock (state.SyncRoot)
            {
                CheckReliableWriteHealth(state);
                if (!state.ConsumerOffsets.TryGetValue(consumerGroup, out long current) || current != expectedNextOffset
                    || current < state.TrimmedBeforeOffset || current > state.NextOffset)
                    throw new InvalidOperationException("可靠消费组不存在或待确认队首已变化。");

                bool enabled = state.ReliableOffsets.TryGetValue(consumerGroup, out long verified);
                if (enabled && verified != current)
                    throw new InvalidDataException("可靠消费组与队列位点不一致。");
                if (enabled && !offset.HasValue)
                    return current;

                long next = current;
                if (offset is long last)
                {
                    if (!enabled)
                        throw new InvalidOperationException("消费组尚未启用可靠消费。");
                    if (last < current || last >= state.NextOffset)
                        throw new ArgumentOutOfRangeException(nameof(offset), "可靠确认必须覆盖队首且不能超出已发布范围。");
                    next = last + 1;
                }

                WriteReliableControl(state, consumerGroup, next, checkpoint: false);
                state.ReliableOffsets[consumerGroup] = next;
                state.SetConsumerOffset(consumerGroup, next);
                if (offset.HasValue)
                {
                    state.ClearDeliveryAttempts(consumerGroup, next);
                    TrimAcknowledgedMessages(state, force: false);
                }
                return next;
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    /// <summary>公开入口不允许绕过收件箱推进、回拨或消耗该组投递次数。</summary>
    private static void RequireOrdinaryGroup(TopicState state, string consumerGroup)
    {
        if (state.ReliableOffsets.ContainsKey(consumerGroup))
            throw new ArgumentException("mq_reliable_consumer_required: 可靠消费组必须通过服务端收件箱确认。", nameof(consumerGroup));
    }

    /// <summary>即使关闭按确认裁剪，也不可因时间或容量限制丢弃可靠组的待处理数据。</summary>
    private static long ReliableRetentionLimit(TopicState state)
        => state.ReliableOffsets.Count == 0 ? long.MaxValue : state.ReliableOffsets.Values.Min();

    private void CheckReliableWriteHealth(TopicState state)
    {
        if (state.ReliableWriteFailed || _singleFileReliableWriteFailed)
            throw new IOException("SonnetMQ 可靠位点持久化结果未知，须重新打开队列核对日志。");
    }

    /// <summary>覆盖规范名称和待消费位点，检测控制记录的错放或内容损坏。此摘要不替代业务完成凭证。</summary>
    private static byte[] ReliableChecksum(string topic, string consumerGroup, long next)
        => SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"SonnetMQ:reliable:v1:{topic}:{consumerGroup}:{next}")));

    /// <summary>控制记录和位点一起落盘。段回收检查点随同一段的 tombstone 统一同步，成功后才允许移除旧段。</summary>
    private void WriteReliableControl(TopicState state, string consumerGroup, long next, bool checkpoint)
    {
        var topic = EncodeName(state.Topic, nameof(state.Topic));
        byte[] group = [ReliableMetaTag, .. EncodeName(consumerGroup, nameof(consumerGroup))];
        var checksum = ReliableChecksum(state.Topic, consumerGroup, next);
        bool single = _options.OpenMode == SonnetMqOpenMode.SingleFile;
        try
        {
            WriteRecordAt(state, RecordTypeReliableAck, topic, group, checksum,
                next, DateTimeOffset.UtcNow.UtcTicks, flush: false, allowRoll: !checkpoint);
            if (checkpoint)
                return;

            var writer = (single ? _singleFileStream : state.Writer)
                ?? throw new IOException("SonnetMQ 可靠位点写入流不可用。");
            writer.Flush(flushToDisk: true);
            if (!ReferenceEquals(state.LastReliableSyncWriter, writer))
            {
                if (single)
                    DirectoryFsync.FlushRequired(Path.GetDirectoryName(RootDirectory)!);
                else
                {
                    DirectoryFsync.FlushRequired(TopicDirectory(state.Topic));
                    DirectoryFsync.FlushRequired(RootDirectory);
                }
                state.LastReliableSyncWriter = writer;
            }
        }
        catch
        {
            // 写入或同步可能已经成功，不能把不确定的启用结果解释为仍允许普通 ACK。
            state.ReliableWriteFailed = true;
            if (single)
                _singleFileReliableWriteFailed = true;
            throw;
        }
    }

    /// <summary>原始段和恢复摘要共用此逻辑。被裁剪的段可能从控制记录开始，位点上界待完整重放后统一检查。</summary>
    private static void RestoreReliableConsumer(TopicState state, long next, ReadOnlySpan<byte> meta, ReadOnlySpan<byte> payload)
    {
        if (meta.Length < 2 || meta.Length > MaxNameBytes + 1 || meta[0] != ReliableMetaTag || payload.Length != SHA256.HashSizeInBytes)
            throw new InvalidDataException("SonnetMQ 可靠消费控制记录长度无效。");
        string group = Encoding.UTF8.GetString(meta[1..]);
        try
        {
            ValidateConsumerGroup(group);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("SonnetMQ 可靠消费控制记录组名无效。", error);
        }
        if (!payload.SequenceEqual(ReliableChecksum(state.Topic, group, next))
            || state.ReliableOffsets.TryGetValue(group, out long previous) && previous > next)
            throw new InvalidDataException("SonnetMQ 可靠消费控制记录校验失败或位点倒退。");
        state.ReliableOffsets[group] = next;
        state.SetConsumerOffset(group, next);
        state.ClearDeliveryAttempts(group, next);
    }

    private static void ValidateOrdinaryControl(TopicState state, string group)
    {
        if (state.ReliableOffsets.ContainsKey(group))
            throw new InvalidDataException("SonnetMQ 可靠消费组之后出现不允许的普通位点记录。");
    }

    /// <summary>保留维护启动前核对实际可用区间，不能把缺少源消息的可靠组静默推进到裁剪水位。</summary>
    private void ValidateReliableConsumers(CancellationToken cancellationToken)
    {
        foreach (var state in _topics.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var pair in state.ReliableOffsets)
            {
                if (pair.Value < state.TrimmedBeforeOffset || pair.Value > state.NextOffset
                    || !state.ConsumerOffsets.TryGetValue(pair.Key, out var current) || current != pair.Value)
                    throw new InvalidDataException("SonnetMQ 可靠消费位点超出日志范围。");
            }
        }
    }
}
