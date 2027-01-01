using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using SonnetDB.Configuration;
using SonnetDB.Hosting;

namespace SonnetDB.Endpoints;

internal static partial class SonnetDbEndpoints
{
    public static void MapSonnetDbEndpoints(this WebApplication app, ServerOptions serverOptions)
    {
        app.MapWebEndpoints(serverOptions);
        app.MapHealthEndpoints(serverOptions);
        app.MapSetupEndpoints();
        app.MapDatabaseEndpoints();
        app.MapAnalysisJobEndpoints();
        app.MapGraphEndpoints();
        app.MapSqlEndpoints();
        app.MapDocumentEndpoints();
        app.MapKvEndpoints();
        // 两个入口必须共用每库的实时、补算并发、字节及补算点数预算。
        var receiptAdmission = new ReceiptAdmission(serverOptions, app.Services.GetRequiredService<TimeProvider>());
        app.MapMqEndpoints(receiptAdmission, serverOptions.EnableMqInboxIngest);
        app.MapFrameEndpoints();
        app.MapObjectStorageEndpoints();
        app.MapManagementContractEndpoints();
        app.MapModbusEndpoints();
        app.MapIngestionEndpoints(receiptAdmission);
        app.MapControlPlaneEndpoints();
        app.MapBackupEndpoints();
        app.MapDiagnosticsEndpoints();
        app.MapSystemAboutEndpoints();
        app.MapConfigurationEndpoints(serverOptions);
        app.MapCopilotEndpoints(serverOptions);
        app.MapSemanticSearchEndpoints();
        app.MapMcp("/mcp/{db}");
    }
}
