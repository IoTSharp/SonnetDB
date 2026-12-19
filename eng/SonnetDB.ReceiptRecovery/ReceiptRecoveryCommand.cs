using System.Diagnostics;
using System.Globalization;
using SonnetDB.Catalog;
using SonnetDB.Engine;
using SonnetDB.Ingest;
using SonnetDB.Kv;
using SonnetDB.Storage.Format;
using SonnetDB.Storage.Segments;
using SonnetDB.Wal;

namespace SonnetDB.ReceiptRecovery;

/// <summary>仅核对离线副本或在显式授权后修复单个指定的多表遥测回执。</summary>
public static class ReceiptRecoveryCommand
{
    private const string Field = "__iotsharp_ingestion_key";
    private const string Prefix = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:";

    private sealed record Request(string Root, string Input, Guid Id, string Digest, long Start, int Count,
        int ExpectedPrefix, int TimeoutSeconds, int OverlayEntries, bool Apply);

    /// <summary>核对参数和磁盘身份，独占开库，复核前缀后才允许按授权补写。只输出阶段、计数和状态。</summary>
    /// <param name="args">固定顺序参数。默认只允许 --offline-copy，写入要求 --offline 和末尾 --apply。</param>
    /// <returns>0 表示指定动作和关库完成，2 参数错误，124 取消，其他失败一律先对账。</returns>
    public static int Main(string[] args)
    {
        string stage = "arguments";
        bool mutationPossible = false;
        var timer = Stopwatch.StartNew();
        try
        {
            if (Parse(args) is not { } request)
            {
                Console.Error.WriteLine("usage: --offline-copy|--offline DB REQUEST UUID SHA256 __iotsharp_ingestion_key START COUNT PREFIX TIMEOUT_SECONDS --server-defaults [--kv-overlay-entries N] [--apply]");
                return 2;
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(request.TimeoutSeconds));
            void Cancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                deadline.Cancel();
            }

            Console.CancelKeyPress += Cancel;
            try
            {
                var token = deadline.Token;
                Console.WriteLine($"mode={(request.Apply ? "apply" : "verify-copy")} pid={Environment.ProcessId} utc={DateTimeOffset.UtcNow:O} deadline_s={request.TimeoutSeconds} open_may_persist_recovery=true");
                stage = "request";
                byte[] body = ReadRequest(request, token);
                stage = "preflight";
                CheckDatabase(request, token);
                var options = OpenOptions(request, token);
                stage = "open";
                var db = Tsdb.Open(options, token);
                try
                {
                    stage = "inspect";
                    var preview = db.RecoverSingleMultiReceipt(request.Id, body, request.Digest, Field, request.Start,
                        Prefix, request.Count, request.ExpectedPrefix, false, token);
                    Console.WriteLine($"stage=inspect verified_prefix={preview.VerifiedPrefix} total={preview.Total} confirmed={preview.Confirmed} elapsed_ms={timer.ElapsedMilliseconds}");
                    if (request.Apply)
                    {
                        if (preview.VerifiedPrefix != request.ExpectedPrefix || preview.Total != request.Count)
                            throw new InvalidDataException();
                        token.ThrowIfCancellationRequested();
                        stage = "apply";
                        mutationPossible = true;
                        var result = db.RecoverSingleMultiReceipt(request.Id, body, request.Digest, Field, request.Start,
                            Prefix, request.Count, request.ExpectedPrefix, true, token);
                        if (!result.Confirmed || result.Total != request.Count || result.Inserted != request.Count - request.ExpectedPrefix)
                            throw new InvalidDataException();
                        Console.WriteLine($"stage=apply inserted={result.Inserted} confirmed={result.Confirmed} elapsed_ms={timer.ElapsedMilliseconds}");
                    }
                    stage = "close";
                }
                finally
                {
                    db.Dispose();
                }
                if (db.LastError is not null)
                    throw new IOException("关库时检测到存储层错误。", db.LastError);
                token.ThrowIfCancellationRequested();
                Console.WriteLine($"completed=true applied={request.Apply} elapsed_ms={timer.ElapsedMilliseconds}");
                return 0;
            }
            finally
            {
                Console.CancelKeyPress -= Cancel;
            }
        }
        catch (Exception ex)
        {
            // 异常正文可能包含路径、设备或字段。写入已开始时，任何退出均须重新对账。
            Console.Error.WriteLine($"completed=false stage={stage} error={ex.GetType().Name} outcome_unknown={mutationPossible} elapsed_ms={timer.ElapsedMilliseconds}");
            return ex is OperationCanceledException or TimeoutException ? 124 : stage == "arguments" ? 2 : 1;
        }
    }

    private static Request? Parse(string[] args)
    {
        if (args.Length is < 11 or > 14)
            return null;
        bool apply = args[^1] == "--apply";
        int length = args.Length - (apply ? 1 : 0);
        if (length is not (11 or 13) || args[0] != (apply ? "--offline" : "--offline-copy")
            || !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2])
            || args[3].Length is not (32 or 36)
            || !Guid.TryParseExact(args[3], args[3].Length == 32 ? "N" : "D", out Guid id) || id == Guid.Empty
            || args[4].Length != 64 || !args[4].All(char.IsAsciiHexDigit) || args[5] != Field
            || !long.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out long start)
            || !Number(args[7], out int count) || count is < 1 or > JsonPointsReader.MultiReceiptLimit
            || start > long.MaxValue - count
            || !Number(args[9], out int seconds) || seconds is < 1 or > 14400 || args[10] != "--server-defaults")
            return null;

        int prefix = -1, overlay = KvOptions.Default.MaxSnapshotOverlayEntries;
        if ((args[8] != "-1" && !Number(args[8], out prefix)) || prefix > count || (apply && prefix < 0))
            return null;
        if (length == 13 && (args[11] != "--kv-overlay-entries" || !Number(args[12], out overlay)
            || overlay is < 1 or > 50_000_000))
            return null;
        return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1])), Path.GetFullPath(args[2]),
            id, args[4].ToLowerInvariant(), start, count, prefix, seconds, overlay, apply);

        static bool Number(string value, out int result)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }

    private static byte[] ReadRequest(Request request, CancellationToken token)
    {
        RejectLink(request.Input);
        using var stream = File.OpenRead(request.Input);
        if (stream.Length is < 1 or > MeasurementReceipt.MaxBytes)
            throw new InvalidDataException();
        var body = new byte[(int)stream.Length];
        stream.ReadExactly(body);
        if (stream.ReadByte() != -1 || MeasurementReceipt.Hash(body) != request.Digest)
            throw new InvalidDataException();
        using var reader = new JsonPointsReader(body);
        var points = reader.ReadReceiptPoints(token, multi: true);
        if (points.Length != request.Count)
            throw new InvalidDataException();
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (points[i] is not { } point || point.Tags.Count != 0 || point.Fields.Count < 2
                || !point.Fields.TryGetValue(Field, out var key) || key.Type != FieldType.String
                || key.AsString() != Prefix + (request.Start + i).ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException();
        }
        return body;
    }

    private static void CheckDatabase(Request request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = request.Root;
        string wal = TsdbPaths.WalDir(root);
        RejectLink(root);
        RejectLink(wal);
        RejectLink(TsdbPaths.SegmentsDir(root));
        RejectLink(TsdbPaths.MeasurementSchemaPath(root));
        RejectLink(TsdbPaths.CatalogPath(root));
        string lease = TsdbPaths.LifecycleLockPath(root);
        if (File.Exists(lease))
            RejectLink(lease);

        // 先拒绝已有活动 owner。正式开库还会再次原子获取同一排他租约，覆盖预检和开库之间的竞争。
        using var check = File.Exists(lease) ? File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (check is not null && !OperatingSystem.IsMacOS())
            check.Lock(0, 1);
        if (File.Exists(TsdbPaths.MeasurementDropIntentPath(root)) || File.Exists(Path.Combine(wal, WalSegmentLayout.LegacyActiveFileName))
            || Directory.EnumerateFiles(wal, "*" + WalSegmentLayout.FlushPublicationExtension).Any()
            || !Directory.EnumerateFiles(wal, "*" + WalSegmentLayout.Extension).Take(100_000)
                .Any(path => WalSegmentLayout.TryParseStartLsn(Path.GetFileName(path), out long lsn) && lsn > 0))
            throw new InvalidDataException();
        var catalog = CatalogFileCodec.Load(TsdbPaths.CatalogPath(root));
        if (catalog.Count == 0 || catalog.PersistenceFormatVersion != CatalogFileCodec.AtomicPointWalFormatVersion)
            throw new InvalidDataException();

        string path = MeasurementReceipt.PathFor(root, request.Id);
        MeasurementReceipt.CheckPath(path);
        var receipt = MeasurementReceipt.Load(path, request.Id);
        if (receipt is null || receipt.Conflict || receipt.Expired || receipt.TargetHash != MeasurementReceipt.Target(null)
            || receipt.PayloadSha256 != request.Digest || receipt.States.Length != request.Count
            || (!receipt.States.All(static state => state == MeasurementReceipt.Unknown)
                && (request.Apply || !receipt.States.All(static state => state == MeasurementReceipt.Confirmed))))
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
    }

    private static TsdbOptions OpenOptions(Request request, CancellationToken token)
    {
        string? configured = Environment.GetEnvironmentVariable("SONNETDB_RECOVERY_CACHE_ROOT");
        string? cache = SegmentOpenIndex.ResolveRoot(configured, request.Root);
        if (!string.IsNullOrWhiteSpace(configured) && cache is null)
            throw new ArgumentException();
        return new TsdbOptions
        {
            RootDirectory = request.Root,
            AllowUserFunctions = false,
            DatabaseOpenTimeout = TimeSpan.FromSeconds(request.TimeoutSeconds),
            SegmentReaderOptions = new SegmentReaderOptions { RecoveryCacheRoot = cache, RecoveryCancellation = token },
            OpenStage = (stage, ms, segments, reused) =>
                Console.WriteLine($"stage={stage} elapsed_ms={ms} segments={segments} reused={reused}"),
            Compaction = new() { Enabled = false },
            BackgroundFlush = new() { Enabled = false },
            Retention = new() { Enabled = false },
            Kv = KvOptions.Default with
            {
                StorageEngine = KvStorageEngine.Lsm,
                LegacyMigration = KvLegacyMigrationMode.Disabled,
                AutoCheckpointEnabled = false,
                CleanupEnabled = false,
                ExpirerEnabled = false,
                MaxSnapshotOverlayEntries = request.OverlayEntries,
            },
        };
    }
}
