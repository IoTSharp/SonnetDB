using SonnetDB.Engine;
using SonnetDB.Storage.Segments;

namespace SonnetDB.Engine.Retention;

/// <summary>
/// 从当前段集合产出一个 <see cref="RetentionPlan"/>。
/// <para>无副作用、纯函数：不修改任何状态，仅做计算。</para>
/// </summary>
public static class RetentionPlanner
{
    /// <summary>
    /// 根据当前 <paramref name="readers"/> 快照、已有墓碑及保留策略，计算 Retention 执行计划。
    /// <list type="bullet">
    ///   <item><description>整段 drop：reader.MaxTimestamp &lt; cutoff → 加入 SegmentsToDrop；</description></item>
    ///   <item><description>部分过期：MinTimestamp &lt; cutoff &lt;= MaxTimestamp → 对每个过期 Block 注入墓碑；</description></item>
    ///   <item><description>已有墓碑覆盖当前 Block 的过期范围时跳过该 Block，后续段仍按各自的时间范围判断；</description></item>
    ///   <item><description>同 (SeriesId, FieldName) 仅产生一条墓碑（去重）；</description></item>
    ///   <item><description>注入数达到 MaxTombstonesPerRound 后仍回收整段过期的数据。</description></item>
    /// </list>
    /// </summary>
    /// <param name="readers">当前所有已打开的 <see cref="SegmentReader"/> 快照。</param>
    /// <param name="existingTombstones">现有 <see cref="TombstoneTable"/>，用于跳过已有等价墓碑。</param>
    /// <param name="policy">Retention 策略。</param>
    /// <returns>本轮 Retention 的执行计划。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null 时抛出。</exception>
    public static RetentionPlan Plan(
        IReadOnlyList<SegmentReader> readers,
        TombstoneTable existingTombstones,
        RetentionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(readers);
        ArgumentNullException.ThrowIfNull(existingTombstones);
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.Enabled || readers.Count == 0)
            return new RetentionPlan(0, [], []);

        long now = policy.NowFn();
        return PlanSnapshot(readers, existingTombstones.SnapshotByKey(), policy, now, CancellationToken.None);
    }

    internal static RetentionPlan PlanSnapshot(
        IReadOnlyList<SegmentReader> readers,
        IReadOnlyDictionary<(ulong SeriesId, string FieldName), Tombstone[]> existingTombstones,
        RetentionPolicy policy,
        long now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!policy.Enabled || readers.Count == 0)
            return new RetentionPlan(0, [], []);

        // 过期计划在写入墓碑或删除段之前计算完成。算术溢出必须使本轮明确失败，
        // 不能把回绕后的截止线当成有效时间而误删数据。
        long cutoff = checked(now - policy.EffectiveTtl);

        var segmentsToDrop = new List<long>();
        // 每个键只扫描一次已有墓碑，缓存覆盖到 cutoff - 1 的最早起点。
        var coveredFrom = new Dictionary<(ulong SeriesId, string FieldName), long>();
        var tombstonesToInject = new List<TombstoneToInject>();

        foreach (var reader in readers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 整段全部过期 → 加入 drop 列表
            if (reader.MaxTimestamp < cutoff)
            {
                segmentsToDrop.Add(reader.Header.SegmentId);
                continue;
            }

            // 墓碑预算只限制部分过期段的处理，后面的整段 drop 不占此预算。
            if (reader.MinTimestamp >= cutoff || tombstonesToInject.Count >= policy.MaxTombstonesPerRound)
                continue;

            // 部分过期：MinTimestamp < cutoff <= MaxTimestamp
            // 遍历该段所有 BlockDescriptor，为过期 block 注入墓碑
            foreach (var block in reader.Blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tombstonesToInject.Count >= policy.MaxTombstonesPerRound)
                    break;

                // 该 block 没有过期点
                if (block.MinTimestamp >= cutoff)
                    continue;

                var key = (block.SeriesId, block.FieldName);

                if (!coveredFrom.TryGetValue(key, out long coverageStart))
                {
                    coverageStart = cutoff;
                    if (existingTombstones.TryGetValue(key, out var existing))
                    {
                        foreach (var tomb in existing)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (tomb.ToTimestamp >= cutoff - 1)
                                coverageStart = Math.Min(coverageStart, tomb.FromTimestamp);
                            if (coverageStart == long.MinValue)
                                break;
                        }
                    }
                    coveredFrom.Add(key, coverageStart);
                }

                // 局部删除可能只覆盖先读到的段，补录段中同一键的时间戳可以更早。
                if (block.MinTimestamp >= coverageStart)
                    continue;

                coveredFrom[key] = long.MinValue;
                tombstonesToInject.Add(new TombstoneToInject(
                    block.SeriesId,
                    block.FieldName,
                    long.MinValue,
                    cutoff - 1));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new RetentionPlan(cutoff, segmentsToDrop.AsReadOnly(), tombstonesToInject.AsReadOnly());
    }
}
