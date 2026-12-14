using System.Security.Cryptography;
using System.Text;
using SonnetDB.Ingest;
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

    internal static string PathFor(string root, Guid id)
    {
        string key = id.ToString("N");
        return Path.Combine(root, DirectoryName, key[..2], key + ".receipt");
    }

    internal static string ExpiredPathFor(string root, Guid id)
        => Path.ChangeExtension(PathFor(root, id), ExpiredSuffix.TrimStart('.'));

    internal static MeasurementReceipt? Load(string path, Guid id)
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
        if (parts.Length != 6 || parts[0] != "SDBR1" || parts[1] != id.ToString("N")
            || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit)
            || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit)
            || parts[4].Length is < 1 or > 512
            || parts[4].Any(static state => state is not (Invalid or Rejected or Confirmed or Unknown))
            || parts[5].Length != 64 || parts[5] != Hash(bytes.AsSpan(0, bytes.Length - 64)))
            throw new InvalidDataException("批写回执格式、标识或校验和无效，禁止重新写入。");
        return new(id, parts[2], parts[3], parts[4]);
    }

    internal static MeasurementReceipt? LoadExpired(string path, Guid id)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 1 or > 1024)
                throw new InvalidDataException("过期批次回执长度无效。");
            bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        string[] parts = Encoding.ASCII.GetString(bytes).Split('\n');
        if (parts.Length != 5 || parts[0] != "SDBE1" || parts[1] != id.ToString("N")
            || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit)
            || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit)
            || parts[4].Length != 64 || parts[4] != Hash(bytes.AsSpan(0, bytes.Length - 64)))
            throw new InvalidDataException("过期批次身份格式或校验和无效，禁止重新写入。");
        return new(id, parts[2], parts[3], string.Empty, Expired: true);
    }

    internal static void ValidateBackupFile(string path, string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string fileName = Path.GetFileName(normalized);
        if (!normalized.StartsWith(DirectoryName + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"回执路径不在 {DirectoryName} 目录内。");
        string idText = fileName.EndsWith(".ack", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^12]
            : Path.GetFileNameWithoutExtension(fileName);
        if (!Guid.TryParseExact(idText, "N", out Guid id) || id == Guid.Empty)
            throw new InvalidDataException($"回执文件名无效：{relativePath}。");
        if (fileName.EndsWith(".ack", StringComparison.OrdinalIgnoreCase))
        {
            string[] lines = File.ReadAllLines(path, Encoding.ASCII);
            if (lines.Length != 3 || lines[0] != "SDBA1" || lines[1] != id.ToString("N")
                || lines[2].Length != 64 || !lines[2].All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"回执对账标记无效：{relativePath}。");
        }
        else if (fileName.EndsWith(ExpiredSuffix, StringComparison.OrdinalIgnoreCase))
        {
            if (LoadExpired(path, id) is null)
                throw new InvalidDataException($"过期回执内容无效：{relativePath}。");
        }
        else if (fileName.EndsWith(".receipt", StringComparison.OrdinalIgnoreCase))
        {
            if (Load(path, id) is null)
                throw new InvalidDataException($"回执内容无效：{relativePath}。");
        }
        else
            throw new InvalidDataException($"回执文件扩展名无效：{relativePath}。");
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
        byte[] body = Encoding.ASCII.GetBytes($"SDBR1\n{BatchId:N}\n{TargetHash}\n{PayloadSha256}\n{States}\n");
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

    internal void PublishExpired(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        byte[] body = Encoding.ASCII.GetBytes($"SDBE1\n{BatchId:N}\n{TargetHash}\n{PayloadSha256}\n");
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
            File.Move(temp, path, overwrite: false);
            ownsTemp = false;
            DirectoryFsync.FlushRequired(directory);
        }
        finally
        {
            if (ownsTemp && File.Exists(temp))
                File.Delete(temp);
        }
    }
}

internal sealed class ReceiptExpiredException(Guid id) : InvalidOperationException($"批次 {id:D} 已过期，禁止静默重写。")
{
    internal Guid BatchId { get; } = id;
}

public sealed partial class Tsdb
{
    // 同 ID 串行，使用固定数量的锁，避免按用户提供的 UUID 无限保留同步对象。
    private readonly SemaphoreSlim[] _receiptLocks = Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly object _receiptMaintenanceSync = new();
    internal Func<DateTimeOffset> ReceiptUtcNow { get; set; } = static () => DateTimeOffset.UtcNow;

    internal MeasurementReceipt? FindReceipt(Guid id, string measurement)
    {
        var receipt = ReadReceipt(id)
            ?? MeasurementReceipt.LoadExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id), id);
        return receipt?.TargetHash == MeasurementReceipt.Hash(Encoding.UTF8.GetBytes(measurement)) ? receipt : null;
    }

    internal bool IsReceiptExpired(Guid id, string measurement, string? payloadSha256 = null)
    {
        string target = MeasurementReceipt.Hash(Encoding.UTF8.GetBytes(measurement));
        var expired = MeasurementReceipt.LoadExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id), id);
        return expired is not null && expired.TargetHash == target
            && (payloadSha256 is null || expired.PayloadSha256 == payloadSha256);
    }

    /// <summary>在读取请求体前执行一次有界回执容量准入检查。</summary>
    internal void EnsureReceiptAdmission()
    {
        if (_options.ReceiptPolicy.MaxBytes == 0 && _options.ReceiptPolicy.MaxLiveBatches == 0)
            return;
        lock (_receiptMaintenanceSync)
        {
            ReceiptCapacitySnapshot capacity = GetReceiptCapacity(_options.ReceiptPolicy.MaxScanEntries);
            if (!capacity.Complete
                || (_options.ReceiptPolicy.MaxBytes > 0 && capacity.Bytes >= _options.ReceiptPolicy.MaxBytes)
                || (_options.ReceiptPolicy.MaxLiveBatches > 0 && capacity.LiveBatches >= _options.ReceiptPolicy.MaxLiveBatches))
                throw new ReceiptCapacityExceededException("逐项回执容量扫描未完成或已达到配置上限，请先完成对账并执行有界清理。");
        }
    }

    internal bool ReceiptIdentityExists(Guid id)
        => ReadReceipt(id) is not null
            || MeasurementReceipt.LoadExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id), id) is not null;

    private MeasurementReceipt? ReadReceipt(Guid id)
    {
        lock (_shutdownSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return MeasurementReceipt.Load(MeasurementReceipt.PathFor(RootDirectory, id), id);
        }
    }

    // null 表示同库 ID 已绑定其他字节或目标。已存在的意图即使只有 unknown 也绝不补写。
    internal async Task<(MeasurementReceipt? Receipt, int Inserted)> WriteReceiptAsync(
        Guid id, string measurement, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (body.Length > MeasurementReceipt.MaxBytes)
            throw new BulkIngestException("逐项批写最多接受 1 MiB。");
        var gate = _receiptLocks[id.GetHashCode() & (_receiptLocks.Length - 1)];
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("等待批次回执超时。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = MeasurementReceipt.Hash(Encoding.UTF8.GetBytes(measurement));
            string digest = MeasurementReceipt.Hash(body.Span);
            if (MeasurementReceipt.LoadExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id), id) is { } expired)
            {
                if (expired.TargetHash == target && expired.PayloadSha256 == digest)
                    throw new ReceiptExpiredException(id);
                return (null, 0);
            }
            if (ReadReceipt(id) is { } existing)
                return (existing.TargetHash == target && existing.PayloadSha256 == digest ? existing : null, 0);

            using var reader = new JsonPointsReader(body, measurementOverride: measurement);
            var points = reader.ReadReceiptPoints(cancellationToken);
            char[] states = points.Select(static p => p is null ? MeasurementReceipt.Invalid : MeasurementReceipt.Unknown).ToArray();
            var pending = new MeasurementReceipt(id, target, digest, new string(states));
            string path = MeasurementReceipt.PathFor(RootDirectory, id);
            lock (_receiptMaintenanceSync)
            {
                if (_options.ReceiptPolicy.MaxBytes > 0 || _options.ReceiptPolicy.MaxLiveBatches > 0)
                {
                    var capacity = GetReceiptCapacity(_options.ReceiptPolicy.MaxScanEntries);
                    if (!capacity.Complete
                        || (_options.ReceiptPolicy.MaxBytes > 0
                            && capacity.Bytes + EstimateReceiptBytes(states.Length) > _options.ReceiptPolicy.MaxBytes)
                        || (_options.ReceiptPolicy.MaxLiveBatches > 0
                            && capacity.LiveBatches >= _options.ReceiptPolicy.MaxLiveBatches))
                        throw new ReceiptCapacityExceededException("逐项回执容量扫描未完成或已达到配置上限，请先完成对账并执行有界清理。");
                }
                EnterBatchWriteAdmission();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pending.Publish(path, replace: false);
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
                    receipt.Publish(path, replace: true);
                    return (receipt, inserted);
                }
                finally
                {
                    ExitBatchWriteAdmission();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static long EstimateReceiptBytes(int pointCount)
        => 6 + 32 + 1 + 64 + 1 + 64 + 1 + pointCount + 1 + 64;

    /// <summary>记录调用方已独立核对的批次摘要，供过期清理使用。</summary>
    public ReceiptDecision AcknowledgeReceipt(Guid id, string measurement, string digest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = _receiptLocks[id.GetHashCode() & (_receiptLocks.Length - 1)];
        gate.Wait(cancellationToken);
        try
        {
            lock (_receiptMaintenanceSync)
            {
                var receipt = ReadReceipt(id);
                if (receipt is null || receipt.TargetHash != MeasurementReceipt.Hash(Encoding.UTF8.GetBytes(measurement))
                    || receipt.PayloadSha256 != digest)
                    return ReceiptDecision.Missing;
                string path = MeasurementReceipt.PathFor(RootDirectory, id) + ".ack";
                if (File.Exists(path))
                    return ReceiptDecision.AlreadyAcknowledged;
                File.WriteAllText(path, $"SDBA1\n{id:N}\n{digest}\n", Encoding.ASCII);
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    file.Flush(flushToDisk: true);
                DirectoryFsync.FlushRequired(Path.GetDirectoryName(path)!);
                return ReceiptDecision.Acknowledged;
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>在已确认且达到保留期后，将活动回执原子转换为不可重写的过期身份。</summary>
    public ReceiptDecision ExpireReceipt(Guid id, TimeSpan retention, bool apply, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        var gate = _receiptLocks[id.GetHashCode() & (_receiptLocks.Length - 1)];
        gate.Wait(cancellationToken);
        try
        {
            lock (_receiptMaintenanceSync)
            {
                string path = MeasurementReceipt.PathFor(RootDirectory, id);
                var receipt = ReadReceipt(id);
                if (receipt is null)
                    return MeasurementReceipt.LoadExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id), id) is not null
                        ? ReceiptDecision.Expired : ReceiptDecision.Missing;
                string ack = path + ".ack";
                var receiptTime = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                if (!File.Exists(ack) || ReceiptUtcNow() - receiptTime < retention)
                    return ReceiptDecision.NotEligible;
                if (!apply)
                    return ReceiptDecision.Acknowledged;
                new MeasurementReceipt(id, receipt.TargetHash, receipt.PayloadSha256, string.Empty, Expired: true)
                    .PublishExpired(MeasurementReceipt.ExpiredPathFor(RootDirectory, id));
                File.Delete(path);
                File.Delete(ack);
                DirectoryFsync.FlushRequired(Path.GetDirectoryName(path)!);
                return ReceiptDecision.Expired;
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>按固定批次数和扫描预算清理已确认的过期批次，未知批次永不删除。</summary>
    public int PruneAcknowledgedReceipts(TimeSpan retention, int maxBatches, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBatches);
        if (maxBatches == 0)
            return 0;
        int done = 0;
        string directory = Path.Combine(RootDirectory, MeasurementReceipt.DirectoryName);
        if (!Directory.Exists(directory))
            return 0;
        int scanned = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "*.receipt", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (done >= maxBatches)
                break;
            if (++scanned > _options.ReceiptPolicy.MaxScanEntries)
                break;
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id))
                continue;
            if (ExpireReceipt(id, retention, apply: true, cancellationToken) == ReceiptDecision.Expired)
                done++;
        }
        return done;
    }

    /// <summary>读取回执存储容量快照。扫描达到预算时 Complete 为 false。</summary>
    public ReceiptCapacitySnapshot GetReceiptCapacity(int maxEntries = 100_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        string directory = Path.Combine(RootDirectory, MeasurementReceipt.DirectoryName);
        if (!Directory.Exists(directory))
            return new(0, 0, 0, true);
        long bytes = 0; int live = 0; int expired = 0; int seen = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (++seen > maxEntries)
                return new(bytes, live, expired, false);
            bytes += new FileInfo(path).Length;
            if (path.EndsWith(MeasurementReceipt.ExpiredSuffix, StringComparison.OrdinalIgnoreCase)) expired++; else if (path.EndsWith(".receipt", StringComparison.OrdinalIgnoreCase)) live++;
        }
        return new(bytes, live, expired, true);
    }
}
