using System.Globalization;
using SonnetDB.Ingest;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Format;

namespace SonnetDB.Engine;

/// <summary>原批次中已经完整核实的连续前缀、本次新增点数、原点数及回执是否已确认。</summary>
internal sealed record ReceiptRecoveryResult(int VerifiedPrefix, int Inserted, int Total, bool Confirmed);

public sealed partial class Tsdb
{
    /// <summary>
    /// 只供独占开库的维护工具处理一份全未知多表回执。仅显式 apply 且前缀与审批值相符时追加缺失后缀。
    /// 不修改队列、应用账本或消费位点。开关库仍按标准流程执行 WAL 恢复及最终刷盘。
    /// </summary>
    internal ReceiptRecoveryResult RecoverSingleMultiReceipt(Guid batchId, ReadOnlyMemory<byte> payload,
        string expectedSha256, string identityField, long expectedStartOffset, string identityPrefix,
        int expectedCount, int expectedPrefix, bool apply = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityField);
        ArgumentException.ThrowIfNullOrWhiteSpace(identityPrefix);
        if (batchId == Guid.Empty || payload.Length is < 1 or > MeasurementReceipt.MaxBytes
            || expectedCount is < 1 or > JsonPointsReader.MultiReceiptLimit
            || expectedPrefix < (apply ? 0 : -1) || expectedPrefix > expectedCount
            || expectedStartOffset < 0 || expectedStartOffset > long.MaxValue - (expectedCount - 1)
            || identityPrefix.Length > 512)
            throw new ArgumentException("原批次、点数、起始位点或要求的已写前缀无效。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        byte[] original = payload.ToArray();
        string digest = MeasurementReceipt.Hash(original);
        if (!string.Equals(expectedSha256, digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("待核对的原文与指定摘要不符。");

        if (_rootDirectoryOwnership is null || _options.Compaction.Enabled || _options.BackgroundFlush.Enabled
            || _options.Retention.Enabled || _options.Kv.ExpirerEnabled || _options.Kv.CleanupEnabled
            || _options.DuplicateTimestampPolicy != DuplicateTimestampPolicy.KeepAll
            || !_options.SegmentReaderOptions.VerifyBlockCrc || !_options.SegmentReaderOptions.VerifyIndexCrc)
            throw new InvalidOperationException("离线对账要求独占开库、关闭后台维护、启用全部段校验并保留同毫秒全部点。");

        var gate = Gate(batchId);
        if (!gate.Wait(TimeSpan.FromSeconds(5), token))
            throw new TimeoutException("原批次仍有未结束的操作。");
        try
        {
            EnterBatchWriteAdmission();
            try
            {
                lock (_schemaSync)
                    lock (_maintenanceSync)
                    {
                        ThrowIfWriteLifecycleClosing();
                        ThrowIfFlushRecoveryFault();
                        var receipt = ReadReceipt(batchId, token);
                        if (receipt is null || receipt.Conflict || receipt.Expired || receipt.AcknowledgedAt != 0
                            || receipt.TargetHash != MeasurementReceipt.Target(null) || receipt.PayloadSha256 != digest
                            || receipt.States.Length != expectedCount)
                            throw new InvalidDataException("原多表回执缺失、已归档、已确认、冲突或身份不匹配。");
                        bool confirmed = receipt.States.All(static s => s == MeasurementReceipt.Confirmed);
                        if (confirmed ? apply : !receipt.States.All(static s => s == MeasurementReceipt.Unknown))
                            throw new InvalidDataException("仅处理全未知回执，且仅允许对全成功回执执行复核。");

                        var points = ReadRecoveryPoints(original, identityField, expectedStartOffset, identityPrefix, expectedCount, token);
                        int prefix = VerifyRecoveryPrefix(points, identityField, token);
                        if (expectedPrefix >= 0 && prefix != expectedPrefix || confirmed && prefix != expectedCount)
                            throw new InvalidDataException($"实际连续前缀 {prefix} 与指定前缀或终态回执不符。");
                        if (confirmed || !apply)
                            return new ReceiptRecoveryResult(prefix, 0, expectedCount, confirmed);

                        // 任何中断都留下原 U。下次必须重新读整个批次并核准新的前缀，不能沿用中断前的计数。
                        for (int i = prefix; i < points.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (WriteManyChunk([points[i]], hasBatchWriteAdmission: false, exactNames: false,
                                token, reportSinglePointRejection: true) != 1)
                                throw new InvalidDataException($"批次第 {i} 项无法确认写入。");
                        }

                        WalGroupCommitTicket sync;
                        lock (_writeSync)
                        {
                            ThrowIfFlushRecoveryFault();
                            sync = _walGroupCommit.Prepare(_walSet!);
                        }
                        sync.Wait();
                        if (VerifyRecoveryPrefix(points, identityField, token) != expectedCount
                            || ReadReceipt(batchId, token) != receipt)
                            throw new InvalidDataException("同步后的全批次复核失败或原回执已变化。");
                        token.ThrowIfCancellationRequested();
                        ThrowIfFlushRecoveryFault();
                        var completed = receipt with { States = new string(MeasurementReceipt.Confirmed, expectedCount) };
                        PublishReceipt(completed, receipt, CancellationToken.None);
                        if (ReadReceipt(batchId, CancellationToken.None) != completed)
                            throw new InvalidDataException("已提交的原批次回执无法复读，需再次独立核验。");
                        return new ReceiptRecoveryResult(prefix, expectedCount - prefix, expectedCount, true);
                    }
            }
            finally { ExitBatchWriteAdmission(); }
        }
        finally { gate.Release(); }
    }

    /// <summary>预检整批的连续来源、原始字段与现有 schema。恢复不允许建表、扩列或有损类型转换。</summary>
    private Point[] ReadRecoveryPoints(ReadOnlyMemory<byte> original, string identityField, long firstOffset,
        string identityPrefix, int count, CancellationToken token)
    {
        using var reader = new JsonPointsReader(original);
        var raw = reader.ReadReceiptPoints(token, multi: true);
        if (raw.Length != count)
            throw new InvalidDataException("原文点数不符。");
        var points = new Point[count];
        int fields = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = raw[i];
            if (point is null || point.Tags.Count != 0 || point.Fields.Count is < 2 or > 512
                || (fields += point.Fields.Count) > 8192
                || !point.Fields.TryGetValue(identityField, out var key) || key.Type != FieldType.String
                || key.AsString() != identityPrefix + (firstOffset + i).ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException($"批次第 {i} 项字段、标签或来源身份不符。");
            points[i] = SnapshotAtomicPointInput(point, token);
        }

        lock (_writeSync)
        {
            var plan = PlanMeasurementSchemasLocked(points, exactNames: false);
            if (plan.ChangedSchemas.Count != 0 || plan.PointCount != count || plan.PromotedIntToFloat)
                throw new InvalidDataException("原始点需要变更已有 schema，拒绝补写。");
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var point = points[i];
                var normalized = plan.NormalizedPoints[i];
                if (normalized is null || normalized.Measurement != point.Measurement
                    || normalized.Fields.Count != point.Fields.Count)
                    throw new InvalidDataException($"批次第 {i} 项目标名称或字段数量不符。");
                foreach (var (name, value) in point.Fields)
                {
                    if (!normalized.Fields.TryGetValue(name, out var stored) || !value.Equals(stored)
                        && !(value.Type == FieldType.Int64 && stored.Type == FieldType.Float64
                            && (Int128)stored.AsDouble() == value.AsLong()))
                        throw new InvalidDataException($"批次第 {i} 项字段名或类型无法无损核对。");
                }
                points[i] = normalized;
            }
        }
        return points;
    }

    /// <summary>
    /// 按原始毫秒读取唯一无标签序列。先匹配键流，再独立匹配该前缀投影出的各稀疏字段流。
    /// 同毫秒混入其他批次、缺字段、空洞或重复点均拒绝。排除墓碑和替换值，避免复活已主动删除的数据。
    /// </summary>
    private int VerifyRecoveryPrefix(Point[] points, string identityField, CancellationToken token)
    {
        var fences = MeasurementDropFenceFile.Load(TsdbPaths.MeasurementDropFencePath(RootDirectory));
        var seen = new bool[points.Length];
        foreach (var group in Enumerable.Range(0, points.Length).GroupBy(i => (points[i].Measurement, points[i].Timestamp)))
        {
            token.ThrowIfCancellationRequested();
            var (measurement, timestamp) = group.Key;
            int[] positions = group.ToArray();
            var fields = positions.SelectMany(i => points[i].Fields.Keys).ToHashSet(StringComparer.Ordinal);
            if (fields.Count > 512 || Catalog.ReadCardinality(measurement, 1, token).SeriesCount != 1
                || Catalog.TryGet(new SeriesKey(measurement)) is not { Tags.Count: 0 } series
                || fences.ContainsKey(series.Id))
                throw new InvalidDataException($"批次第 {positions[0]} 项没有可唯一核对的原始序列。");

            var range = new TimeRange(timestamp, timestamp);
            var budget = new TimeSeriesReadBudget(2_097_152, 64 * 1024 * 1024, 4096, token);
            using var view = CaptureMeasurementReadView(() => Query.CaptureMeasurementReadView(
                new HashSet<ulong> { series.Id }, fields, range, token, token.ThrowIfCancellationRequested, budget), token);
            int present = 0;
            foreach (var key in Read(identityField))
            {
                if (present >= positions.Length || !key.Value.Equals(points[positions[present]].Fields[identityField]))
                    throw new InvalidDataException($"批次第 {positions[0]} 项所在毫秒的来源键重复、错序或混入其他来源。");
                seen[positions[present++]] = true;
            }
            foreach (string field in fields)
            {
                if (field == identityField)
                    continue;
                using var actual = Read(field).GetEnumerator();
                for (int i = 0; i < present; i++)
                {
                    if (points[positions[i]].Fields.TryGetValue(field, out var expected)
                        && (!actual.MoveNext() || !actual.Current.Value.Equals(expected)))
                        throw new InvalidDataException($"批次第 {positions[i]} 项的原字段缺失或不匹配。");
                }
                if (actual.MoveNext())
                    throw new InvalidDataException($"批次第 {positions[0]} 项所在毫秒有无法归属的额外字段值。");
            }

            IEnumerable<DataPoint> Read(string field)
            {
                token.ThrowIfCancellationRequested();
                if (Tombstones.IsCovered(series.Id, field, timestamp)
                    || view.Replacements?.Values.ContainsKey((series.Id, field, timestamp)) == true)
                    throw new InvalidDataException("核验范围含删除或字段替换记录。");
                return view.Execute(new PointQuery(series.Id, field, range, positions.Length + 1));
            }
        }
        int prefix = Array.IndexOf(seen, false);
        if (prefix < 0)
            return points.Length;
        if (Array.IndexOf(seen, true, prefix) >= 0)
            throw new InvalidDataException("原批次可见来源不构成连续前缀。");
        return prefix;
    }
}
