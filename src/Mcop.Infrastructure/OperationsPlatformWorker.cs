using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed class OperationsPlatformWorker(
    IServiceScopeFactory scopeFactory,
    IHostedLoopLivenessRegistry liveness,
    ILogger<OperationsPlatformWorker> logger)
    : BackgroundService
{
    private readonly IdleBackoff backoff = new(
        TimeSpan.FromMilliseconds(500),
        HostedLoopPolicy.MaximumIdleDelay);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.OperationsPlatform);
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.OperationsPlatform);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processed = await scope.ServiceProvider
                    .GetRequiredService<OperationsPlatformService>()
                    .ProcessDueWorkAsync(stoppingToken);
                liveness.Heartbeat(PlatformHostedLoops.OperationsPlatform);
                if (processed)
                {
                    backoff.Reset();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Operationsplatform coordinator cycle failed safely.");
            }

            await Task.Delay(backoff.Next(), stoppingToken);
        }
    }
}
