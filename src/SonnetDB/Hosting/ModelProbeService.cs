using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Engine;
using SonnetDB.Graphs;
using SonnetDB.Model;
using SonnetDB.ObjectStorage;
using SonnetDB.Query;
using SonnetDB.Tables;
using SonnetMQ;

namespace SonnetDB.Hosting;

internal sealed record ModelProbeResult(string Model, string Database, int Status, long? LastCompletedUnixSeconds);

internal sealed class ModelProbeService : BackgroundService
{
    internal const string MeterName = "SonnetDB.Server.ModelProbes";
    internal const string StatusMetric = "sonnetdb_model_probe_status";
    internal const string CompletedMetric = "sonnetdb_model_probe_last_completed_timestamp_seconds";
    private const int Passed = 1;
    private const int Failed = 0;
    private const int Unconfigured = -1;
    private const int NoData = -2;
    private const int MaxDatabases = 8;
    private const string StatusHelp = "Last model probe result: 1 passed, 0 failed, -1 unconfigured, -2 pending or no data.";
    private const string CompletedHelp = "Unix timestamp in seconds of the last model probe result.";

    private static readonly TimeSeriesPreflightOptions TimeSeriesBudget = new()
    {
        MaxSamplePoints = 1,
        MaxSourcePoints = 8192,
        MaxSources = 128,
        MaxSourceBytes = 4 * 1024 * 1024,
    };

    private readonly TsdbRegistry _registry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ModelProbeService> _logger;
    private readonly TimeSpan _timeout;
    private readonly ModelProbeTarget[] _targets;
    private readonly ModelProbeResult[] _results;

    public ModelProbeService(
        IMeterFactory meterFactory,
        IOptions<ServerOptions> options,
        TsdbRegistry registry,
        SonnetMqStore mq,
        TimeProvider timeProvider,
        ILogger<ModelProbeService> logger)
    {
        ModelProbeOptions settings = options.Value.Observability.ModelProbes;
        ValidateOptions(settings);
        Enabled = settings.Enabled;
        IntervalSeconds = settings.IntervalSeconds;
        _timeout = TimeSpan.FromMilliseconds(settings.TimeoutMilliseconds);
        _registry = registry;
        _timeProvider = timeProvider;
        _logger = logger;
        _targets = Enabled ? CreateTargets(settings, mq) : [];
        _results = _targets.Select(static target => new ModelProbeResult(
            target.Model, target.Database, target.Check is null ? Unconfigured : NoData, null)).ToArray();

        Meter = meterFactory.Create(MeterName);
        if (Enabled)
        {
            Meter.CreateObservableGauge<long>(StatusMetric, ObserveStatus, description: StatusHelp);
            Meter.CreateObservableGauge<long>(CompletedMetric, ObserveCompletion, description: CompletedHelp);
        }
    }

    internal Meter Meter { get; }

    internal bool Enabled { get; }

    internal int IntervalSeconds { get; }

    internal ModelProbeResult[] GetSnapshot()
    {
        var snapshot = new ModelProbeResult[_results.Length];
        for (int position = 0; position < snapshot.Length; position++)
            snapshot[position] = Volatile.Read(ref _results[position]);
        return snapshot;
    }

    internal static void ValidateOptions(ModelProbeOptions options)
    {
        const string section = "SonnetDBServer:Observability:ModelProbes";
        if (!options.Enabled)
            return;
        if (options.IntervalSeconds is < 10 or > 3600)
            throw new InvalidOperationException($"{section}:IntervalSeconds 必须在 10 到 3600 之间。");
        if (options.TimeoutMilliseconds is < 50 or > 5000)
            throw new InvalidOperationException($"{section}:TimeoutMilliseconds 必须在 50 到 5000 之间。");
        if (options.Databases.Length > MaxDatabases)
            throw new InvalidOperationException($"{section}:Databases 最多配置 {MaxDatabases} 项。");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in options.Databases)
        {
            if (!TsdbRegistry.IsValidName(target.Database) || !names.Add(target.Database))
                throw new InvalidOperationException($"{section}:Databases 的 Database 名称无效或重复。");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_targets.Any(static target => target.Check is not null))
            return;

        try
        {
            // Host 生命周期内运行。每轮最多 65 项，轮间等待固定间隔，服务器停止时一并取消。
            do
            {
                await ProbeAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), _timeProvider, stoppingToken).ConfigureAwait(false);
            } while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProbeAsync(CancellationToken stoppingToken)
    {
        for (int position = 0; position < _targets.Length; position++)
        {
            stoppingToken.ThrowIfCancellationRequested();
            ModelProbeTarget target = _targets[position];
            if (target.Check is not { } check)
                continue;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task<bool> task = Task.Run(() => check(deadline.Token), stoppingToken);
            try
            {
                bool found = await task.WaitAsync(_timeout, _timeProvider, stoppingToken).ConfigureAwait(false);
                Record(position, found ? Passed : NoData);
            }
            catch (TimeoutException) when (!task.IsCompleted)
            {
                Record(position, Failed);
                LogProbeFailure(_logger, target.Model, "timeout");
                await deadline.CancelAsync().ConfigureAwait(false);
                // 有些底层点读同步等待 I/O。发布超时结果后等待原操作退出，避免重叠调用。
                try
                {
                    await task.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    ObserveAfterStop(task);
                    throw;
                }
                catch (Exception)
                {
                    // 超时结果已经记录，此处仅观察原操作的终态。
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                ObserveAfterStop(task);
                throw;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                Record(position, Failed);
                LogProbeFailure(_logger, target.Model, error.GetType().Name);
            }
        }
    }

    private static void ObserveAfterStop(Task task)
    {
        _ = task.ContinueWith(static faulted => _ = faulted.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Record(int position, int status)
    {
        ModelProbeTarget target = _targets[position];
        Volatile.Write(ref _results[position],
            new ModelProbeResult(target.Model, target.Database, status, _timeProvider.GetUtcNow().ToUnixTimeSeconds()));
    }

    private ModelProbeTarget[] CreateTargets(ModelProbeOptions settings, SonnetMqStore mq)
    {
        var targets = new List<ModelProbeTarget>();
        ModelProbeDatabaseOptions[] databases = settings.Databases.Length == 0 ? [new()] : settings.Databases;
        foreach (var entry in databases)
        {
            Add("timeseries", entry.TimeSeriesId.HasValue && IsSet(entry.TimeSeriesField),
                (database, token) => Task.FromResult(ReadTimeSeries(database, entry.TimeSeriesId!.Value, entry.TimeSeriesField!, token)));
            Add("relational", IsSet(entry.Table) && entry.TableKey.HasValue,
                (database, _) => Task.FromResult(ReadTable(database, entry.Table!, entry.TableKey!.Value)));
            Add("kv", IsSet(entry.KvKeyspace) && IsSet(entry.KvKey),
                (database, _) => Task.FromResult(database.Keyspaces.TryGetOpened(entry.KvKeyspace!)?.GetEntry(entry.KvKey!) is not null));
            Add("document", IsSet(entry.DocumentCollection) && IsSet(entry.DocumentId),
                (database, _) => Task.FromResult(ReadDocument(database, entry.DocumentCollection!, entry.DocumentId!)));
            Add("fulltext", IsSet(entry.FullTextCollection) && IsSet(entry.FullTextIndex),
                (database, _) => Task.FromResult(database.Documents.TryGetOpened(entry.FullTextCollection!)
                    ?.TryGetLoadedFullTextDocumentCount(entry.FullTextIndex!) > 0));
            Add("vector", IsSet(entry.VectorCollection) && IsSet(entry.VectorIndex),
                (database, _) => Task.FromResult(ReadVector(database, entry.VectorCollection!, entry.VectorIndex!)));
            Add("object", IsSet(entry.ObjectBucket) && IsSet(entry.ObjectKey),
                (database, token) => SndbObjectStore.ProbeReadAsync(database, entry.ObjectBucket!, entry.ObjectKey!, token));
            Add("graph", IsSet(entry.Graph) && entry.GraphVertexId.HasValue,
                (database, _) => Task.FromResult(ReadGraph(database, entry.Graph!, entry.GraphVertexId!.Value)));

            void Add(string model, bool configured, Func<Tsdb, CancellationToken, Task<bool>> check)
            {
                targets.Add(new(model, entry.Database, configured
                    ? token => _registry.TryGet(entry.Database, out Tsdb database)
                        ? check(database, token)
                        : Task.FromResult(false)
                    : null));
            }
        }

        targets.Add(new("mq", "", IsSet(settings.MqTopic)
            ? _ => Task.FromResult(mq.HasRetainedMessages(settings.MqTopic!))
            : null));
        return targets.ToArray();
    }

    private static bool ReadTimeSeries(Tsdb database, ulong seriesId, string field, CancellationToken token)
    {
        if (database.Catalog.TryGet(seriesId) is null)
            return false;

        var query = new PointQuery(seriesId, field, TimeRange.All, Limit: 1)
        {
            Direction = QueryDirection.Descending,
        };
        using var points = database.Query.ExecuteDiagnosticSample(query, new TimeSeriesReadBudget(TimeSeriesBudget, token)).GetEnumerator();
        return points.MoveNext();
    }

    private static bool ReadTable(Tsdb database, string name, long key)
        => database.Tables.TryGetOpened(new TableObjectName(name))?.GetByPrimaryKey([key]) is not null;

    private bool ReadDocument(Tsdb database, string collection, string id)
    {
        if (database.Documents.TryGetOpened(collection) is not { } store)
            return false;
        var rows = store.ReadForSqlMaterialization(
            afterId: null, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), out bool expired, id);
        return rows.Count != 0 && !expired;
    }

    private static bool ReadVector(Tsdb database, string collection, string index)
    {
        var store = database.Documents.TryGetOpened(collection);
        var definition = store?.Schema.TryGetVectorIndex(index);
        return definition is not null && store!.GetVectorIndexHealth(definition).GraphVectorCount > 0;
    }

    private static bool ReadGraph(Tsdb database, string graph, long vertexId)
    {
        if (database.Graphs.TryGetOpened(graph) is not { } store)
            return false;

        using var read = store.BeginRead();
        return read.GetVertex(new GraphElementId(vertexId)) is not null;
    }

    private static bool IsSet(string? value) => !string.IsNullOrWhiteSpace(value);

    private IEnumerable<Measurement<long>> ObserveStatus() => GetSnapshot().Select(
        static row => Measure(row.Status, row));

    private IEnumerable<Measurement<long>> ObserveCompletion() => GetSnapshot()
        .Where(static row => row.LastCompletedUnixSeconds.HasValue)
        .Select(static row => Measure(row.LastCompletedUnixSeconds!.Value, row));

    private static Measurement<long> Measure(long value, ModelProbeResult row)
        => new(value, new KeyValuePair<string, object?>("model", row.Model), new KeyValuePair<string, object?>("database", row.Database));

    internal string RenderPrometheus()
    {
        if (!Enabled)
            return "";

        var builder = new StringBuilder();
        ModelProbeResult[] results = GetSnapshot();
        AppendHeader(builder, StatusMetric, StatusHelp);
        foreach (var row in results)
            AppendValue(builder, StatusMetric, row, row.Status);

        AppendHeader(builder, CompletedMetric, CompletedHelp);
        foreach (var row in results)
        {
            if (row.LastCompletedUnixSeconds is long timestamp)
                AppendValue(builder, CompletedMetric, row, timestamp);
        }

        return builder.ToString();
    }

    private static void AppendHeader(StringBuilder builder, string metric, string help)
    {
        builder.Append("# HELP ").Append(metric).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(metric).AppendLine(" gauge");
    }

    private static void AppendValue(StringBuilder builder, string metric, ModelProbeResult row, long value)
    {
        builder.Append(metric).Append("{model=\"").Append(row.Model)
            .Append("\",database=\"").Append(row.Database).Append("\"} ")
            .AppendLine(value.ToString(CultureInfo.InvariantCulture));
    }

    private static readonly Action<ILogger, string, string, Exception?> ProbeFailure =
        LoggerMessage.Define<string, string>(LogLevel.Debug, new EventId(4100, nameof(ModelProbeService)),
            "Model probe {Model} failed with {ErrorCategory}");

    private static void LogProbeFailure(ILogger logger, string model, string category)
        => ProbeFailure(logger, model, category, null);

    private sealed record ModelProbeTarget(string Model, string Database, Func<CancellationToken, Task<bool>>? Check);
}
