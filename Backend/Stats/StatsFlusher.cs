namespace ApiGateway.Backend.Stats;

/// <summary>Vuelca <see cref="IStatsStore"/> a disco periódicamente (y una última vez al apagar).</summary>
public sealed class StatsFlusher(IStatsStore store, ILogger<StatsFlusher> logger) : BackgroundService
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await store.FlushAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Error volcando estadísticas a disco.");
                }
            }
        }
        finally
        {
            try
            {
                await store.FlushAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error en el volcado final de estadísticas al apagar.");
            }
        }
    }
}
