using System.Text.Json.Nodes;

namespace ApiGateway.Backend.Servers;

/// <summary>
/// Arma, al vuelo y en cada pedido (nada se cachea), el documento OpenAPI que el propio gateway
/// expone — un catálogo con los endpoints únicos de cada Server (deduplicados entre sus Instances,
/// igual que la vista de endpoints del panel). Al no cachear nada, cualquier alta/baja de servidor o
/// instancia, o relectura de Swagger (manual o automática tras volver a estar online), se refleja
/// de inmediato en el próximo pedido a este documento.
/// </summary>
internal static class GatewayOpenApiBuilder
{
    public static JsonObject Build(IReadOnlyList<ServerEntry> servers)
    {
        var paths = new JsonObject();

        foreach (var server in servers)
        {
            var slug = ServerSlug.Compute(server.Name);
            var uniqueEndpoints = new HashSet<(string Method, string Path)>();

            foreach (var instance in server.Instances)
            {
                foreach (var endpoint in instance.Endpoints)
                {
                    uniqueEndpoints.Add((endpoint.Method, endpoint.Path));
                }
            }

            foreach (var (method, path) in uniqueEndpoints)
            {
                var gatewayPath = $"/{slug}{(path.StartsWith('/') ? path : "/" + path)}";

                if (!paths.TryGetPropertyValue(gatewayPath, out var pathItemNode) || pathItemNode is not JsonObject pathItem)
                {
                    pathItem = new JsonObject();
                    paths[gatewayPath] = pathItem;
                }

                pathItem[method.ToLowerInvariant()] = new JsonObject
                {
                    ["tags"] = new JsonArray(server.Name),
                    ["summary"] = $"{method} {path} ({server.Name})",
                    ["responses"] = new JsonObject
                    {
                        ["200"] = new JsonObject { ["description"] = "OK" },
                    },
                };
            }
        }

        return new JsonObject
        {
            ["openapi"] = "3.0.1",
            ["info"] = new JsonObject
            {
                ["title"] = "API Gateway",
                ["version"] = "1.0.0",
                ["description"] = "Catálogo dinámico de endpoints únicos disponibles detrás de cada servidor configurado.",
            },
            ["paths"] = paths,
        };
    }
}
