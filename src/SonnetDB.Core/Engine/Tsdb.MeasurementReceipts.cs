using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SonnetDB.Exceptions;
using SonnetDB.Ingest;
using SonnetDB.Model;
using SonnetDB.Wal;

namespace SonnetDB.Engine;

// 每个字符对应一个原始下标。只持久化摘要和状态，不保存标签及原始数据。
internal sealed record MeasurementReceipt(Guid BatchId, string TargetHash, string PayloadSha256, string States, bool Expired = false)
{
    internal const int MaxBytes = 1024 * 1024;
    internal const string DirectoryName = "measurement-receipts";
    internal const char Invalid = 'I', Rejected = 'R', Confirmed = 'C', Unknown = 'U';
    internal const string ExpiredSuffix = ".expired";

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // 0xff 不是合法的 UTF-8 字节，和所有单表目标的 UTF-8 输入分域。各点的表名由原文摘要绑定。
    private static readonly string MultiTarget = Hash([0xff, 0x01]);
    internal static string Target(string? measurement)
        => measurement is null ? MultiTarget : Hash(Encoding.UTF8.GetBytes(measurement));

    internal static string PathFor(string root, Guid id)
    {
        string key = id.ToString("N");
        return Path.Combine(root, DirectoryName, key[..2], key + ".receipt");
    }

    internal long AcknowledgedAt { get; init; }
    internal bool Conflict { get; init; }
    internal int Length => 234 + States.Length + (Conflict || AcknowledgedAt != 0 ? 21 : 0);

    internal static string ExpiredPathFor(string root, Guid id) => MeasurementReceiptArchive.PathFor(root, id);

    internal static string LegacyPath(string root, Guid id) => Path.ChangeExtension(PathFor(root, id), ".expired");

    internal static void CheckPath(string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        RejectLink(Path.GetDirectoryName(parent)!);
        RejectLink(parent);
        RejectLink(path);
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("回执目录或文件不能是重解析点。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static MeasurementReceipt? Load(string path, Guid id, bool expired = false)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 1 or > 1024)
                throw new InvalidDataException("批写回执长度无效。");
            bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        string[] parts = Encoding.ASCII.GetString(bytes).Split('\n');
        bool multi = parts[0] == "SDBR3";
        bool marked = parts[0] == "SDBR2" || (multi && parts.Length == 7);
        if (parts.Length != (expired ? 5 : marked ? 7 : 6)
            || (expired ? parts[0] != "SDBE1" : parts[0] is not ("SDBR1" or "SDBR2" or "SDBR3"))
            || (!expired && multi != (parts[2] == MultiTarget))
            || parts[1] != id.ToString("N")
            || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit)
            || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit)
            || parts[^1].Length != 64 || parts[^1] != Hash(bytes.AsSpan(0, bytes.Length - 64)))
            throw new InvalidDataException("批写回执格式、标识或校验和无效，禁止重新写入。");
        if (expired)
            return new(id, parts[2], parts[3], string.Empty, true);
        int limit = multi ? JsonPointsReader.MultiReceiptLimit : JsonPointsReader.SingleReceiptLimit;
        if (parts[4].Length < 1 || parts[4].Length > limit || parts[4].Any(static state => state is not (Invalid or Rejected or Confirmed or Unknown)))
            throw new InvalidDataException("回执状态无效。");
        var receipt = new MeasurementReceipt(id, parts[2], parts[3], parts[4]);
        if (!marked)
            return receipt;
        if (parts[5] == "X0000000000000000000")
            return receipt with { Conflict = true };
        if (parts[5].Length != 20 || parts[5][0] != 'A' || receipt.States.Contains(Unknown)
            || !long.TryParse(parts[5].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            || ticks <= 0 || ticks > DateTimeOffset.MaxValue.Ticks)
            throw new InvalidDataException("回执确认标记无效。");
        return receipt with { AcknowledgedAt = ticks };
    }

    internal static void ValidateBackupFile(string path, string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string name = Path.GetFileName(normalized);
        if (name.Length == 12 && name.EndsWith(ExpiredSuffix, StringComparison.Ordinal))
        {
            MeasurementReceiptArchive.Validate(path, normalized);
            return;
        }
        if (name.Length < 33 || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out Guid id) || id == Guid.Empty
            || normalized != $"{DirectoryName}/{name[..2]}/{name}" || name[..32] != id.ToString("N"))
            throw new InvalidDataException("回执路径无效。");
        string suffix = name[32..];
        if (suffix == ".receipt.ack")
        {
            // 旧版确认不带内层校验和，保留供审计，不能用来授权删除。
            using var file = File.OpenRead(path);
            Span<byte> bytes = stackalloc byte[104];
            if (file.Length != bytes.Length)
                throw new InvalidDataException("旧回执确认长度无效。");
            file.ReadExactly(bytes);
            string ack = Encoding.ASCII.GetString(bytes);
            if (!ack.StartsWith($"SDBA1\n{id:N}\n", StringComparison.Ordinal) || ack[^1] != '\n'
                || !ack[39..^1].All(char.IsAsciiHexDigit))
                throw new InvalidDataException("旧回执确认无效。");
            return;
        }
        if (suffix is not (".receipt" or ExpiredSuffix) || Load(path, id, suffix == ExpiredSuffix) is null)
            throw new InvalidDataException("回执文件无效。");
    }

    internal void Publish(string path, bool replace)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            string parent = Path.GetDirectoryName(directory)!;
            DirectoryFsync.FlushRequired(Path.GetDirectoryName(parent)!);
            DirectoryFsync.FlushRequired(parent);
        }
        string marker = Conflict ? "X0000000000000000000\n" : AcknowledgedAt > 0
            ? "A" + AcknowledgedAt.ToString("D19", CultureInfo.InvariantCulture) + "\n" : "";
        string version = TargetHash == MultiTarget ? "SDBR3" : marker.Length == 0 ? "SDBR1" : "SDBR2";
        byte[] body = Encoding.ASCII.GetBytes($"{version}\n{BatchId:N}\n{TargetHash}\n{PayloadSha256}\n{States}\n{marker}");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownsTemp = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                file.Write(body);
                file.Write(Encoding.ASCII.GetBytes(Hash(body)));
                file.Flush(flushToDisk: true);
            }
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

public sealed partial class Tsdb
{
    // 同 ID 串行，使用固定数量的锁，避免按用户提供的 UUID 无限保留同步对象。
    private readonly SemaphoreSlim[] _receiptLocks = Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly object _receiptMaintenanceSync = new();
    internal Func<DateTimeOffset> ReceiptUtcNow { get; set; } = static () => DateTimeOffset.UtcNow;
    private ReceiptCapacitySnapshot? _receiptCapacity;

    internal MeasurementReceipt? FindReceipt(Guid id, string? measurement)
    {
        var receipt = InspectReceipt(id, default);
        return receipt?.TargetHash == MeasurementReceipt.Target(measurement) ? receipt : null;
    }

    internal MeasurementReceipt? InspectReceipt(Guid id, CancellationToken token)
    {
        lock (_shutdownSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ReadReceipt(id, token);
        }
    }

    private MeasurementReceipt? ReadReceipt(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = MeasurementReceipt.PathFor(RootDirectory, id);
        string legacy = MeasurementReceipt.LegacyPath(RootDirectory, id);
        MeasurementReceipt.CheckPath(path);
        MeasurementReceipt.CheckPath(legacy);
        MeasurementReceipt.CheckPath(MeasurementReceipt.ExpiredPathFor(RootDirectory, id));
        // 先看原件再读归档，清理与 GET 并发时不会跨过两份记录。
        var live = MeasurementReceipt.Load(path, id);
        var archived = MeasurementReceipt.Load(legacy, id, expired: true)
            ?? MeasurementReceiptArchive.Find(RootDirectory, id, token);
        if (live is not null && archived is not null && (live.PayloadSha256 != archived.PayloadSha256
            || live.TargetHash != archived.TargetHash || live.Conflict || live.States.Contains(MeasurementReceipt.Unknown)))
            throw new InvalidDataException("活动回执与过期身份冲突。");
        return archived ?? live;
    }

    private SemaphoreSlim Gate(Guid id) => _receiptLocks[id.GetHashCode() & (_receiptLocks.Length - 1)];

    private void PublishReceipt(MeasurementReceipt receipt, MeasurementReceipt? previous, CancellationToken token)
    {
        // 锁仅覆盖容量计账和文件发布。逐点写入和 WAL 同步不占用维护锁。
        lock (_receiptMaintenanceSync)
        {
            token.ThrowIfCancellationRequested();
            var policy = _options.ReceiptPolicy;
            int growth = receipt.Length - (previous?.Length ?? 0);
            // 只限制新身份。已有回执首次确认也要增加 21 字节，拒绝确认会令满额库无法清理。
            if (previous is null && (policy.MaxBytes > 0 || policy.MaxLiveBatches > 0))
            {
                var capacity = _receiptCapacity ?? ScanCapacity(policy.MaxScanEntries, token);
                if (capacity.Complete)
                    _receiptCapacity = capacity;
                if (!capacity.Complete || policy.MaxBytes > 0 && growth > policy.MaxBytes - capacity.Bytes
                    || policy.MaxLiveBatches > 0 && capacity.LiveBatches >= policy.MaxLiveBatches)
                    throw new ReceiptCapacityExceededException("回执容量不足或扫描不完整，请核查容量并对账。");
            }
            try
            {
                receipt.Publish(MeasurementReceipt.PathFor(RootDirectory, receipt.BatchId), replace: previous is not null);
                if (_receiptCapacity is { } current)
                    _receiptCapacity = current with
                    {
                        Bytes = current.Bytes + growth,
                        LiveBatches = current.LiveBatches + (previous is null ? 1 : 0),
                    };
            }
            catch
            {
                _receiptCapacity = null;
                throw;
            }
        }
    }

    private void MarkConflict(MeasurementReceipt receipt)
    {
        if (!receipt.Expired && !receipt.Conflict)
            PublishReceipt(receipt with { Conflict = true, AcknowledgedAt = 0 }, receipt, CancellationToken.None);
    }

    /// <summary>单表路径指定固定目标，多表路径传 null 并要求每个点声明 measurement。共用库级 UUID 和同步屏障。</summary>
    internal async Task<(MeasurementReceipt? Receipt, int Inserted)> WriteReceiptAsync(
        Guid id, string? measurement, ReadOnlyMemory<byte> body, CancellationToken cancellationToken,
        Action<int>? admitNewBatch = null, Action<int>? registerInbox = null)
    {
        if (body.Length > MeasurementReceipt.MaxBytes)
            throw new BulkIngestException("逐项批写最多接受 1 MiB。");
        // 收件箱在获得写入权前必须确认信封和点数。登记可能获取 MQ 锁，禁止在持有回执门闩时调用。
        Point?[]? prepared = null;
        if (registerInbox != null)
        {
            using var validator = new JsonPointsReader(body, measurementOverride: measurement);
            prepared = validator.ReadReceiptPoints(cancellationToken, multi: measurement is null);
            registerInbox(prepared.Length);
        }
        var gate = Gate(id);
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("等待批次回执超时。");
        try
        {
            EnterBatchWriteAdmission();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = MeasurementReceipt.Target(measurement);
                string digest = MeasurementReceipt.Hash(body.Span);
                if (ReadReceipt(id, cancellationToken) is { } existing)
                {
                    if (existing.TargetHash != target || existing.PayloadSha256 != digest)
                    {
                        MarkConflict(existing);
                        return (null, 0);
                    }
                    if (existing.Expired)
                        throw new ReceiptExpiredException(id);
                    return (existing, 0);
                }
                using var reader = new JsonPointsReader(body, measurementOverride: measurement);
                var points = prepared ?? reader.ReadReceiptPoints(cancellationToken, multi: measurement is null);
                cancellationToken.ThrowIfCancellationRequested();
                admitNewBatch?.Invoke(points.Length);
                char[] states = points.Select(static p => p is null ? MeasurementReceipt.Invalid : MeasurementReceipt.Unknown).ToArray();
                var pending = new MeasurementReceipt(id, target, digest, new string(states));
                PublishReceipt(pending, null, cancellationToken);
                int inserted = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (points[i] is not { } point)
                        continue;
                    int count = WriteManyChunk([point], hasBatchWriteAdmission: false, exactNames: false,
                        cancellationToken, reportSinglePointRejection: true);
                    states[i] = count == 1 ? MeasurementReceipt.Confirmed : MeasurementReceipt.Rejected;
                    inserted += count;
                }

                // 即使常规写入仅缓存 WAL，回执也必须在数据的同步屏障之后发布。
                if (inserted > 0 && !_options.SyncWalOnEveryWrite)
                {
                    WalGroupCommitTicket sync;
                    lock (_writeSync)
                    {
                        ThrowIfFlushRecoveryFault();
                        sync = _walGroupCommit.Prepare(_walSet!);
                    }
                    sync.Wait();
                }
                var receipt = pending with { States = new string(states) };
                PublishReceipt(receipt, pending, CancellationToken.None);
                return (receipt, inserted);
            }
            finally { ExitBatchWriteAdmission(); }
        }
        finally { gate.Release(); }
    }

    private ReceiptDecision MaintainReceipt(Guid id, Func<ReceiptDecision> action, CancellationToken token)
    {
        var gate = Gate(id);
        if (!gate.Wait(TimeSpan.FromSeconds(5), token))
            throw new TimeoutException("等待回执维护超时。");
        try
        {
            EnterBatchWriteAdmission();
            try
            {
                lock (_receiptMaintenanceSync)
                {
                    token.ThrowIfCancellationRequested();
                    return action();
                }
            }
            finally { ExitBatchWriteAdmission(); }
        }
        finally { gate.Release(); }
    }

    /// <summary>将摘要确认时间与已知逐点结果写入同一份带校验和的记录。重复确认不重置保留期。</summary>
    public ReceiptDecision AcknowledgeReceipt(Guid id, string measurement, string digest, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(measurement);
        return AcknowledgeReceiptCore(id, measurement, digest, cancellationToken);
    }

    /// <summary>按路径对应的目标域及请求摘要核对身份，防止同一 UUID 跨单表和多表接口确认。</summary>
    internal ReceiptDecision AcknowledgeReceiptCore(Guid id, string? measurement, string digest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new ArgumentException("需要 SHA-256 摘要。", nameof(digest));
        return MaintainReceipt(id, () =>
        {
            var receipt = ReadReceipt(id, cancellationToken);
            if (receipt is null)
                return ReceiptDecision.Missing;
            if (receipt.TargetHash != MeasurementReceipt.Target(measurement)
                || !string.Equals(receipt.PayloadSha256, digest, StringComparison.OrdinalIgnoreCase))
            {
                MarkConflict(receipt);
                return ReceiptDecision.Conflict;
            }
            if (receipt.Expired)
                return ReceiptDecision.Expired;
            if (receipt.Conflict)
                return ReceiptDecision.Conflict;
            if (receipt.States.Contains(MeasurementReceipt.Unknown))
                return ReceiptDecision.NotEligible;
            if (receipt.AcknowledgedAt != 0)
                return ReceiptDecision.AlreadyAcknowledged;
            PublishReceipt(receipt with { AcknowledgedAt = ReceiptUtcNow().UtcTicks }, receipt, cancellationToken);
            return ReceiptDecision.Acknowledged;
        }, cancellationToken);
    }

    /// <summary>仅归档已明确确认、无冲突且保留期已满的批次。先同步不可重写身份再删除原件。</summary>
    public ReceiptDecision ExpireReceipt(Guid id, TimeSpan retention, bool apply, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        return MaintainReceipt(id, () =>
        {
            string path = MeasurementReceipt.PathFor(RootDirectory, id);
            var identity = ReadReceipt(id, cancellationToken);
            if (identity is null)
                return ReceiptDecision.Missing;
            // 归档发布后若原件删除失败，重复执行时仍要重新校验原件和归档。
            var receipt = identity.Expired ? MeasurementReceipt.Load(path, id) : identity;
            if (receipt is null)
                return ReceiptDecision.Expired;
            if (receipt.Conflict || receipt.States.Contains(MeasurementReceipt.Unknown) || receipt.AcknowledgedAt == 0
                || ReceiptUtcNow().UtcTicks - receipt.AcknowledgedAt < retention.Ticks)
                return ReceiptDecision.NotEligible;
            if (!apply)
                return ReceiptDecision.Eligible;
            try
            {
                long growth = MeasurementReceiptArchive.Add(RootDirectory, receipt, cancellationToken);
                File.Delete(path);
                DirectoryFsync.FlushRequired(Path.GetDirectoryName(path)!);
                if (_receiptCapacity is { } current)
                    _receiptCapacity = current with
                    {
                        Bytes = current.Bytes + growth - receipt.Length,
                        LiveBatches = current.LiveBatches - 1,
                        ExpiredBatches = current.ExpiredBatches + (growth == 0 ? 0 : 1),
                    };
            }
            catch
            {
                _receiptCapacity = null;
                throw;
            }
            return ReceiptDecision.Expired;
        }, cancellationToken);
    }

    private IEnumerable<FileInfo> ReceiptFiles(CancellationToken token)
    {
        var directory = new DirectoryInfo(Path.Combine(RootDirectory, MeasurementReceipt.DirectoryName));
        try
        {
            if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("回执目录不能为重解析点。");
        }
        catch (DirectoryNotFoundException) { yield break; }
        catch (FileNotFoundException) { yield break; }
        foreach (var bucket in directory.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (bucket is not DirectoryInfo shard || bucket.Name.Length != 2 || !bucket.Name.All(char.IsAsciiHexDigit)
                || (bucket.Attributes & FileAttributes.ReparsePoint) != 0 || bucket.Name != bucket.Name.ToLowerInvariant())
                throw new InvalidDataException("回执目录分桶无效。");
            foreach (var entry in shard.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry is not FileInfo file || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("回执目录包含非普通文件。");
                yield return file;
            }
        }
    }

    /// <summary>在单次扫描预算和 30 秒期限内，最多处理 1024 个已对账批次。未扫描的文件保留。</summary>
    public int PruneAcknowledgedReceipts(TimeSpan retention, int maxBatches, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBatches);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBatches, 1024);
        if (maxBatches == 0)
            return 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        int done = 0;
        foreach (var file in ReceiptFiles(deadline.Token).Take(_options.ReceiptPolicy.MaxScanEntries))
        {
            if (file.Extension != ".receipt" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out Guid id)
                || id == Guid.Empty || file.FullName != Path.GetFullPath(MeasurementReceipt.PathFor(RootDirectory, id)))
                continue;
            if (ExpireReceipt(id, retention, true, deadline.Token) == ReceiptDecision.Expired && ++done >= maxBatches)
                break;
        }
        return done;
    }

    /// <summary>强制有界重计容量。未扫描完成时返回下界，不能用于批准新批次。</summary>
    public ReceiptCapacitySnapshot GetReceiptCapacity(int maxEntries = 1_000_000, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        lock (_shutdownSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_receiptMaintenanceSync)
            {
                _receiptCapacity = null;
                var result = ScanCapacity(Math.Min(maxEntries, _options.ReceiptPolicy.MaxScanEntries), cancellationToken);
                if (result.Complete)
                    _receiptCapacity = result;
                return result;
            }
        }
    }

    internal MeasurementReceiptPolicy ReceiptLimits => _options.ReceiptPolicy;

    private ReceiptCapacitySnapshot ScanCapacity(int maxEntries, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        long bytes = 0;
        int live = 0, expired = 0, scanned = 0;
        try
        {
            foreach (var file in ReceiptFiles(deadline.Token).Take(maxEntries + 1))
            {
                if (++scanned > maxEntries)
                    return new(bytes, live, expired, false);
                bytes = checked(bytes + file.Length);
                if (file.Extension == ".receipt")
                    live++;
                else if (file.Extension == MeasurementReceipt.ExpiredSuffix)
                {
                    string relative = Path.GetRelativePath(RootDirectory, file.FullName).Replace('\\', '/');
                    if (file.Name.Length == 12)
                        expired += MeasurementReceiptArchive.Validate(file.FullName, relative, deadline.Token);
                    else
                    {
                        MeasurementReceipt.ValidateBackupFile(file.FullName, relative);
                        expired++;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(bytes, live, expired, false);
        }
        return new(bytes, live, expired, true);
    }
}
