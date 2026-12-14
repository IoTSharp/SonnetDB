using System.Security.Cryptography;
using System.Text;
using SonnetDB.Ingest;
using SonnetDB.Wal;

namespace SonnetDB.Engine;

// 每个字符对应一个原始下标。只持久化摘要和状态，不保存标签及原始数据。
internal sealed record MeasurementReceipt(Guid BatchId, string TargetHash, string PayloadSha256, string States)
{
    internal const int MaxBytes = 1024 * 1024;
    internal const string DirectoryName = "measurement-receipts";
    internal const char Invalid = 'I', Rejected = 'R', Confirmed = 'C', Unknown = 'U';

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string PathFor(string root, Guid id)
    {
        string key = id.ToString("N");
        return Path.Combine(root, DirectoryName, key[..2], key + ".receipt");
    }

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
}

public sealed partial class Tsdb
{
    // 同 ID 串行，使用固定数量的锁，避免按用户提供的 UUID 无限保留同步对象。
    private readonly SemaphoreSlim[] _receiptLocks = Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    internal MeasurementReceipt? FindReceipt(Guid id, string measurement)
    {
        var receipt = ReadReceipt(id);
        return receipt?.TargetHash == MeasurementReceipt.Hash(Encoding.UTF8.GetBytes(measurement)) ? receipt : null;
    }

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
            if (ReadReceipt(id) is { } existing)
                return (existing.TargetHash == target && existing.PayloadSha256 == digest ? existing : null, 0);

            using var reader = new JsonPointsReader(body, measurementOverride: measurement);
            var points = reader.ReadReceiptPoints(cancellationToken);
            char[] states = points.Select(static p => p is null ? MeasurementReceipt.Invalid : MeasurementReceipt.Unknown).ToArray();
            var pending = new MeasurementReceipt(id, target, digest, new string(states));
            string path = MeasurementReceipt.PathFor(RootDirectory, id);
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
        finally
        {
            gate.Release();
        }
    }
}
