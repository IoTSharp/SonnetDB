using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Documents;
using SonnetDB.Graphs;
using SonnetDB.Hosting;
using SonnetDB.Model;
using SonnetDB.ObjectStorage;
using SonnetDB.Tables;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Tests;

public sealed class ModelProbeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProbeObservesNineModelsAndExportsStatusInBothMetricsModes(bool fullExporter)
    {
        string root = Path.Combine(Path.GetTempPath(), "sonnetdb-model-probes-" + Guid.NewGuid().ToString("N"));
        var point = Point.Create("probe_series", 10, null,
            new Dictionary<string, FieldValue> { ["value"] = FieldValue.FromDouble(1) });
        var options = new ServerOptions
        {
            DataRoot = root,
            AllowAnonymousProbes = true,
            Tokens = new Dictionary<string, string> { ["t"] = ServerRoles.Admin },
            Observability = new ObservabilityOptions
            {
                Prometheus = new PrometheusOptions { Enabled = fullExporter },
                ModelProbes = new ModelProbeOptions
                {
                    Enabled = true,
                    TimeoutMilliseconds = 5000,
                    MqTopic = "probe_topic",
                    Databases =
                    [
                        new()
                        {
                            Database = "probe",
                            TimeSeriesId = SeriesId(point),
                            TimeSeriesField = "value",
                            Table = "probe_table",
                            TableKey = 1,
                            KvKeyspace = "probe_kv",
                            KvKey = "health",
                            DocumentCollection = "probe_documents",
                            DocumentId = "1",
                            FullTextCollection = "probe_documents",
                            FullTextIndex = "probe_ft",
                            VectorCollection = "probe_documents",
                            VectorIndex = "probe_vector",
                            ObjectBucket = "probe-bucket",
                            ObjectKey = "health",
                            Graph = "probe_graph",
                            GraphVertexId = 1,
                        },
                        new()
                        {
                            Database = "empty",
                            TimeSeriesId = 42,
                            TimeSeriesField = "value",
                            KvKeyspace = "unopened",
                            KvKey = "key",
                        },
                        new()
                        {
                            Database = "failed",
                            KvKeyspace = "invalid/name",
                            KvKey = "key",
                        },
                    ],
                },
            },
        };

        try
        {
            await using var app = TestServerHost.Build(options);
            var registry = app.Services.GetRequiredService<TsdbRegistry>();
            Assert.True(registry.TryCreate("probe", out var database));
            Assert.True(registry.TryCreate("empty", out var empty));
            Assert.True(registry.TryCreate("failed", out _));
            database.Write(point);

            database.Tables.Create(TableSchema.Create("probe_table", [("id", TableColumnType.Int64, false)], ["id"]));
            database.Tables.Open("probe_table").Upsert([1L]);
            database.Keyspaces.Open("probe_kv").Put("health", [1]);
            database.Documents.Create(DocumentCollectionSchema.Create("probe_documents",
                fullTextIndexes: [new DocumentFullTextIndexDefinition("probe_ft", ["$.body"], "unicode")],
                vectorIndexes: [new DocumentVectorIndexDefinition("probe_vector", "$.embedding", 3)]));
            database.Documents.Open("probe_documents").Upsert("1", """{"body":"healthy","embedding":[0,1,0]}""");
            var objects = new SndbObjectStore(database);
            objects.CreateBucket("probe-bucket");
            using var content = new MemoryStream([1]);
            await objects.PutObjectAsync("probe-bucket", "health", content);
            var graph = database.Graphs.Create("probe_graph");
            var transaction = graph.BeginTransaction(Guid.NewGuid());
            transaction.UpsertVertex(new GraphElementId(1), 0, [new LabelId(1)], []);
            transaction.Commit();
            app.Services.GetRequiredService<SonnetMqStore>().Publish("probe_topic", [1]);

            await app.StartAsync();
            var probes = app.Services.GetRequiredService<ModelProbeService>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ModelProbeResult[] rows = probes.GetSnapshot();
            for (int attempt = 0; attempt < 100 && rows.Count(row => row.LastCompletedUnixSeconds.HasValue) < 12; attempt++)
            {
                await Task.Delay(50, deadline.Token);
                rows = probes.GetSnapshot();
            }

            Assert.Equal(8, rows.Count(row => row.Database == "probe" && row.Status == 1 && row.LastCompletedUnixSeconds.HasValue));
            Assert.Contains(rows, row => row.Model == "mq" && row.Database == "" && row.Status == 1 && row.LastCompletedUnixSeconds.HasValue);
            Assert.Contains(rows, row => row.Model == "timeseries" && row.Database == "empty" && row.Status == -2 && row.LastCompletedUnixSeconds.HasValue);
            Assert.Contains(rows, row => row.Model == "kv" && row.Database == "empty" && row.Status == -2 && row.LastCompletedUnixSeconds.HasValue);
            Assert.Contains(rows, row => row.Model == "graph" && row.Database == "empty" && row.Status == -1 && !row.LastCompletedUnixSeconds.HasValue);
            Assert.Contains(rows, row => row.Model == "kv" && row.Database == "failed" && row.Status == 0 && row.LastCompletedUnixSeconds.HasValue);
            Assert.DoesNotContain("unopened", empty.Keyspaces.List());

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            using var client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };
            string metrics = await client.GetStringAsync("/metrics", deadline.Token);
            Assert.Contains("sonnetdb_model_probe_status{", metrics, StringComparison.Ordinal);
            Assert.Contains("sonnetdb_model_probe_last_completed_timestamp_seconds{", metrics, StringComparison.Ordinal);
            Assert.Contains("database=\"probe\"", metrics, StringComparison.Ordinal);
            Assert.DoesNotContain("probe_topic", metrics, StringComparison.Ordinal);
            Assert.DoesNotContain("probe-bucket", metrics, StringComparison.Ordinal);
            await app.StopAsync();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProbeConfigurationRejectsDuplicateDatabasesAndInvalidBounds()
    {
        Assert.Throws<InvalidOperationException>(() => ModelProbeService.ValidateOptions(new ModelProbeOptions
        {
            Enabled = true,
            Databases = [new() { Database = "probe" }, new() { Database = "PROBE" }],
        }));
        Assert.Throws<InvalidOperationException>(() => ModelProbeService.ValidateOptions(new ModelProbeOptions
        {
            Enabled = true,
            TimeoutMilliseconds = 0,
        }));
    }

    private static ulong SeriesId(Point point)
        => new SonnetDB.Catalog.SeriesCatalog().GetOrAdd(point).Id;
}
