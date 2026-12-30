namespace ApiGateway.Backend.Stats;

public interface IStatsStore
{
    /// <summary>Incrementa en memoria — no toca disco (ver <see cref="FlushAsync"/>, llamado periódicamente por <c>StatsFlusher</c>).</summary>
    void Record(string serverName, string instanceId, string method, string path, int statusCode);

    Task<IReadOnlyList<EndpointStatusStat>> GetForDateAsync(string date);

    /// <summary>Fechas (más reciente primero) para las que hay algún dato — usado para poblar el selector de fecha del panel.</summary>
    Task<IReadOnlyList<string>> GetAvailableDatesAsync();

    /// <summary>Vuelca lo acumulado en memoria a disco y descarta filas más viejas que la retención configurada.</summary>
    Task FlushAsync(CancellationToken cancellationToken = default);
}
