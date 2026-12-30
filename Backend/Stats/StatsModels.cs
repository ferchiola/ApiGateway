namespace ApiGateway.Backend.Stats;

/// <summary>Cuántas veces, en un día dado, una instancia devolvió un status code puntual para un endpoint puntual.</summary>
public sealed record EndpointStatusStat
{
    /// <summary>Día en UTC, formato "yyyy-MM-dd" — es una estadística diaria, no por pedido individual.</summary>
    public required string Date { get; init; }

    public required string ServerName { get; init; }

    public required string InstanceId { get; init; }

    public required string Method { get; init; }

    /// <summary>Template OpenAPI (ej. "/pet/{petId}"), no la URL concreta — si no, cada pedido generaría una fila distinta en vez de acumular.</summary>
    public required string Path { get; init; }

    public required int StatusCode { get; init; }

    public required long Count { get; init; }
}
