using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SonnetDB.Hosting;

/// <summary>在宿主停止 HTTP 监听和释放数据库之前，先按配置排空 SQL 请求准入。</summary>
internal sealed class SqlHttpAdmissionShutdownHook(
    SqlHttpRequestAdmission admission,
    ILogger<SqlHttpAdmissionShutdownHook> logger) : IHostedLifecycleService
{
    /// <inheritdoc />
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await admission.DrainAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("SQL 请求排空达到配置期限，继续关闭服务。未确认的写入需要对账。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("宿主取消了 SQL 请求排空等待。未确认的写入需要对账。");
        }
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
