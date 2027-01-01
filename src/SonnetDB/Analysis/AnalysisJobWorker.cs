using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SonnetDB;

/// <summary>周期性运行分析任务 dispatcher 的后台宿主服务。</summary>
internal sealed class AnalysisJobWorker : BackgroundService
{
    private readonly AnalysisJobDispatcher _dispatcher;
    private readonly ILogger<AnalysisJobWorker> _logger;

    /// <summary>创建分析 worker。</summary>
    public AnalysisJobWorker(
        AnalysisJobDispatcher dispatcher,
        ILogger<AnalysisJobWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(logger);
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _dispatcher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "分析任务 worker 轮询失败，下一轮继续恢复。 ");
            }
        }
    }
}
