using System.Text.Json;

namespace ApiGateway.Backend.Servers;

public sealed record SwaggerDiscoveryResult
{
    public required List<EndpointInfo> Endpoints { get; init; }

    public required string BaseUrl { get; init; }
}

/// <summary>Lee un documento Swagger/OpenAPI y extrae método+ruta de cada operación (misma forma en Swagger 2.0 y OpenAPI 3.x), además de la URL base real de la API.</summary>
internal static class SwaggerEndpointFetcher
{
    private static readonly HashSet<string> HttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "put", "post", "delete", "options", "head", "patch", "trace",
    };

    public static async Task<SwaggerDiscoveryResult?> TryFetchAsync(HttpClient client, string swaggerUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(swaggerUrl, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!document.RootElement.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var endpoints = new List<EndpointInfo>();
            foreach (var pathProperty in paths.EnumerateObject())
            {
                if (pathProperty.Value.ValueKind != JsonValueKind.Object) continue;

                foreach (var methodProperty in pathProperty.Value.EnumerateObject())
                {
                    if (!HttpMethods.Contains(methodProperty.Name)) continue;
                    endpoints.Add(new EndpointInfo { Method = methodProperty.Name.ToUpperInvariant(), Path = pathProperty.Name });
                }
            }

            var baseUrl = ResolveBaseUrl(document.RootElement, new Uri(swaggerUrl));
            return new SwaggerDiscoveryResult { Endpoints = endpoints, BaseUrl = baseUrl };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return null;
        }
    }

    public static async Task<bool> IsReachableAsync(HttpClient client, string swaggerUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(swaggerUrl, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// La URL del Swagger no es necesariamente la URL base de la API real (pueden vivir en hosts
    /// distintos) — hay que leerla del propio documento: "servers" en OpenAPI 3.x, "host"+"basePath"
    /// en Swagger 2.0. Si no declara ninguno, se asume (con esa limitación documentada acá) que la
    /// API vive bajo el mismo origen que el Swagger.
    /// </summary>
    private static string ResolveBaseUrl(JsonElement root, Uri swaggerUri)
    {
        if (root.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
        {
            foreach (var server in servers.EnumerateArray())
            {
                if (server.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                {
                    var url = urlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return new Uri(swaggerUri, url).ToString().TrimEnd('/');
                    }
                }
            }
        }

        if (root.TryGetProperty("host", out var hostProp) && hostProp.ValueKind == JsonValueKind.String)
        {
            var host = hostProp.GetString();
            if (!string.IsNullOrWhiteSpace(host))
            {
                var basePath = root.TryGetProperty("basePath", out var basePathProp) && basePathProp.ValueKind == JsonValueKind.String
                    ? basePathProp.GetString() ?? ""
                    : "";

                var scheme = swaggerUri.Scheme;
                if (root.TryGetProperty("schemes", out var schemesProp) && schemesProp.ValueKind == JsonValueKind.Array)
                {
                    var first = schemesProp.EnumerateArray().FirstOrDefault();
                    if (first.ValueKind == JsonValueKind.String && first.GetString() is { } firstScheme && !string.IsNullOrWhiteSpace(firstScheme))
                    {
                        scheme = firstScheme;
                    }
                }

                return $"{scheme}://{host}{basePath}".TrimEnd('/');
            }
        }

        return $"{swaggerUri.Scheme}://{swaggerUri.Authority}";
    }
}
