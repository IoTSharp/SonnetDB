using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Copilot;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Kv;
using SonnetDB.Mcp;
using SonnetMQ;

namespace SonnetDB.Endpoints;

internal static partial class SonnetDbEndpoints
{
    private static void MapIngestionEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetRequiredService<TsdbRegistry>();
        var grants = app.Services.GetRequiredService<GrantsStore>();
        var metrics = app.Services.GetRequiredService<ServerMetrics>();
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value;
        var admission = new ReceiptAdmission(options, app.Services.GetRequiredService<TimeProvider>());
        int retention = options.MeasurementReceiptRetentionHours;
        ArgumentOutOfRangeException.ThrowIfNegative(retention);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retention, 87_600);

        app.MapGet("/v1/db/{db}/json/receipts/capacity", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            await MeasurementReceiptHandler.HandleCapacityAsync(ctx, tsdb, admission, retention).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/json/receipts/review", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            await MeasurementReceiptHandler.HandleMaintenanceAsync(ctx, tsdb, retention, review: true).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/json/receipts/cleanup", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            await MeasurementReceiptHandler.HandleMaintenanceAsync(ctx, tsdb, retention, review: false).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/measurements/{m}/json/receipts/{batchId}/ack", async
            (HttpContext ctx, string db, string m, string batchId) => await HandleReceiptAsync(ctx, db, m, batchId, true));
        app.MapMethods("/v1/db/{db}/measurements/{m}/json/receipts/{batchId}", ["POST", "GET"],
            async (HttpContext ctx, string db, string m, string batchId) => await HandleReceiptAsync(ctx, db, m, batchId, false));
        app.MapPost("/v1/db/{db}/points/receipts/{batchId}/ack", async
            (HttpContext ctx, string db, string batchId) => await HandleReceiptAsync(ctx, db, null, batchId, true));
        app.MapMethods("/v1/db/{db}/points/receipts/{batchId}", ["POST", "GET"],
            async (HttpContext ctx, string db, string batchId) => await HandleReceiptAsync(ctx, db, null, batchId, false));

        async Task HandleReceiptAsync(HttpContext ctx, string db, string? measurement, string batchId, bool acknowledge)
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Write).ConfigureAwait(false))
                return;
            if (acknowledge)
                await MeasurementReceiptHandler.HandleAcknowledgeAsync(ctx, tsdb, measurement, batchId).ConfigureAwait(false);
            else
                await MeasurementReceiptHandler.HandleAsync(ctx, tsdb, measurement, batchId, metrics, admission).ConfigureAwait(false);
        }

        app.MapGet("/v1/db/{db}/geo/{measurement}/trajectory", async (HttpContext ctx, string db, string measurement) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var databasePermission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, databasePermission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            await GeoEndpointHandler.HandleTrajectoryAsync(ctx, tsdb, measurement).ConfigureAwait(false);
        });

        // ---- PR #44：批量入库快路径三端点（绕开 SQL parser）----
        // PR #47：批量端点 payload 可达数百 MB，移除 Kestrel 默认 30MB 上限。
        app.MapPost("/v1/db/{db}/measurements/{m}/lp", async (HttpContext ctx, string db, string m) =>
            await HandleBulkAsync(ctx, registry, grants, metrics, db, m, BulkIngestEndpointHandler.Format.LineProtocol).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        app.MapPost("/v1/db/{db}/measurements/{m}/json", async (HttpContext ctx, string db, string m) =>
            await HandleBulkAsync(ctx, registry, grants, metrics, db, m, BulkIngestEndpointHandler.Format.Json).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        app.MapPost("/v1/db/{db}/measurements/{m}/bulk", async (HttpContext ctx, string db, string m) =>
            await HandleBulkAsync(ctx, registry, grants, metrics, db, m, BulkIngestEndpointHandler.Format.BulkValues).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        // ---- InfluxDB 兼容写入端点：让 Telegraf / EMQX / influx CLI 等生态工具可直接对接 ----
        // v1: POST /write?db=<db>&precision=<n|u|ms|s>
        // v2: POST /api/v2/write?bucket=<db>&org=<ignored>&precision=<ns|us|ms|s>
        // 与 /v1/db/{db}/measurements/{m}/lp 的关键差别：measurement 来自每行 LP，而非 URL。
        app.MapPost("/write", async (HttpContext ctx) =>
            await InfluxLineProtocolEndpointHandler.HandleAsync(
                ctx, registry, grants, metrics, InfluxLineProtocolEndpointHandler.ApiVersion.V1).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        app.MapPost("/api/v2/write", async (HttpContext ctx) =>
            await InfluxLineProtocolEndpointHandler.HandleAsync(
                ctx, registry, grants, metrics, InfluxLineProtocolEndpointHandler.ApiVersion.V2).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        // ---- Prometheus Remote Write v1 兼容入站端点 ----
        // POST /api/v1/prom/write?db=<name>，body = snappy(block) + protobuf(prometheus.WriteRequest)
        // 让 Prometheus / VictoriaMetrics agent / Grafana Alloy / OpenTelemetry Collector 直接对接 SonnetDB。
        app.MapPost("/api/v1/prom/write", async (HttpContext ctx) =>
            await PrometheusRemoteWriteEndpointHandler.HandleAsync(ctx, registry, grants, metrics).ConfigureAwait(false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

    }

    private static async Task HandleBulkAsync(
        HttpContext ctx,
        TsdbRegistry registry,
        GrantsStore grants,
        ServerMetrics metrics,
        string db,
        string measurement,
        BulkIngestEndpointHandler.Format format)
    {
        if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
            return;
        var databasePermission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
        if (!await TryRequireDatabasePermissionAsync(ctx, db, databasePermission, DatabasePermission.Write).ConfigureAwait(false))
            return;
        if (string.IsNullOrWhiteSpace(measurement) || measurement.Length > 255)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                $"非法 measurement 名 '{measurement}'。").ConfigureAwait(false);
            return;
        }
        await BulkIngestEndpointHandler.HandleAsync(ctx, tsdb, measurement, format, metrics).ConfigureAwait(false);
    }
}
