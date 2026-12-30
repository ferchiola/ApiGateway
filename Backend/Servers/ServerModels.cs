namespace ApiGateway.Backend.Servers;

public sealed record EndpointInfo
{
    public required string Method { get; init; }

    public required string Path { get; init; }
}

/// <summary>
/// Un nodo concreto detrás de un Server — es acá donde vive la URL de Swagger. Un Server puede
/// tener varias Instances para redundancia o balanceo de carga, cada una con su propio estado de
/// alcanzabilidad y su propia lista de endpoints (pueden desalinearse momentáneamente entre sí
/// durante un despliegue progresivo, por eso se trackean por separado en vez de a nivel Server).
/// </summary>
public sealed record InstanceEntry
{
    /// <summary>Identificador estable (no editable) — el Name es sólo una etiqueta y no hace falta que sea único.</summary>
    public required string Id { get; init; }

    public string? Name { get; init; }

    public required string SwaggerUrl { get; init; }

    /// <summary>
    /// Dirección real a la que el gateway reenvía el tráfico — se deduce del propio documento
    /// Swagger ("servers"/"host"+"basePath"), no de la URL del Swagger en sí (pueden vivir en
    /// hosts distintos). Null si todavía no se pudo determinar (p. ej. nunca respondió).
    /// </summary>
    public string? BaseUrl { get; init; }

    /// <summary>Último estado de alcanzabilidad conocido — no se borra la lista de endpoints cuando pasa a false.</summary>
    public bool Online { get; init; } = true;

    public DateTimeOffset? LastCheckedUtc { get; init; }

    public DateTimeOffset? LastEndpointsRefreshUtc { get; init; }

    public List<EndpointInfo> Endpoints { get; init; } = [];
}

/// <summary>Cómo el gateway elige a cuál instancia reenviar un endpoint puntual cuando hay más de una disponible.</summary>
public sealed record EndpointRoutingPolicy
{
    public required string Method { get; init; }

    public required string Path { get; init; }

    /// <summary>"RoundRobin" (default) o "Preferred".</summary>
    public string Mode { get; init; } = "RoundRobin";

    /// <summary>Sólo aplica cuando Mode es "Preferred" — Id de la instancia elegida.</summary>
    public string? PreferredInstanceId { get; init; }
}

/// <summary>
/// Agrupación lógica (sólo nombre + nota) — toda la conectividad real (Swagger, endpoints, estado)
/// vive en sus Instances.
/// </summary>
public sealed record ServerEntry
{
    public required string Name { get; init; }

    public string? Note { get; init; }

    public List<InstanceEntry> Instances { get; init; } = [];

    public List<EndpointRoutingPolicy> EndpointPolicies { get; init; } = [];
}
