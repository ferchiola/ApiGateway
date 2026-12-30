using Microsoft.Extensions.Primitives;

namespace ApiGateway.Backend.Servers;

public interface IServerStore
{
    Task<IReadOnlyList<ServerEntry>> GetAllAsync();

    Task<ServerEntry?> GetAsync(string serverName);

    Task<ServerEntry> AddServerAsync(string name, string? note);

    Task<bool> DeleteServerAsync(string name);

    /// <summary>Da de alta la instancia y busca sus endpoints de inmediato (si el Swagger no responde, queda sin endpoints y marcada offline — no bloquea el alta). Null si el Server no existe.</summary>
    Task<InstanceEntry?> AddInstanceAsync(string serverName, string? instanceName, string swaggerUrl, CancellationToken cancellationToken = default);

    /// <summary>Vuelve a leer el Swagger de esa instancia ahora. Si falla, conserva la última lista de endpoints conocida.</summary>
    Task<InstanceEntry?> RefreshInstanceEndpointsAsync(string serverName, string instanceId, CancellationToken cancellationToken = default);

    /// <summary>Sólo actualiza el estado de alcanzabilidad de la instancia (usado por el chequeo de salud en background) — no toca los endpoints.</summary>
    Task MarkInstanceOnlineStatusAsync(string serverName, string instanceId, bool online, CancellationToken cancellationToken = default);

    Task<bool> DeleteInstanceAsync(string serverName, string instanceId);

    /// <summary>Define cómo el gateway elige instancia para un endpoint puntual ("RoundRobin" o "Preferred" + PreferredInstanceId). Null si el Server no existe.</summary>
    Task<ServerEntry?> SetEndpointPolicyAsync(string serverName, string method, string path, string mode, string? preferredInstanceId, CancellationToken cancellationToken = default);

    /// <summary>Se cancela cada vez que cambia algo que afecta el ruteo del gateway (altas/bajas, relecturas, políticas) — usado para recargar la config del proxy dinámicamente.</summary>
    IChangeToken GetReloadToken();
}
