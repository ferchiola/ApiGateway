namespace ApiGateway.Backend.Servers;

/// <summary>
/// Chequea periódicamente si cada instancia sigue respondiendo su Swagger. Si una instancia estaba
/// offline y vuelve a responder, dispara automáticamente una relectura de sus endpoints (puede
/// haber cambiado mientras estuvo caída).
/// </summary>
public sealed class ServerHealthMonitor(
    IServerStore store,
    IHttpClientFactory httpClientFactory,
    ILogger<ServerHealthMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                await CheckAllAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error chequeando el estado de las instancias.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAllAsync(CancellationToken stoppingToken)
    {
        var servers = await store.GetAllAsync();
        var client = httpClientFactory.CreateClient(nameof(ServerHealthMonitor));

        foreach (var server in servers)
        {
            foreach (var instance in server.Instances)
            {
                if (stoppingToken.IsCancellationRequested) return;

                var reachable = await SwaggerEndpointFetcher.IsReachableAsync(client, instance.SwaggerUrl, stoppingToken);

                if (reachable && !instance.Online)
                {
                    logger.LogInformation("Instancia '{InstanceId}' de '{ServerName}' volvió a estar en línea — releyendo endpoints.", instance.Id, server.Name);
                    await store.RefreshInstanceEndpointsAsync(server.Name, instance.Id, stoppingToken);
                }
                else
                {
                    await store.MarkInstanceOnlineStatusAsync(server.Name, instance.Id, reachable, stoppingToken);
                }
            }
        }
    }
}
