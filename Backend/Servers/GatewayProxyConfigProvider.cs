using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Configuration;

namespace ApiGateway.Backend.Servers;

/// <summary>
/// Arma la configuración de YARP (rutas + clusters) a partir del estado actual de <see cref="IServerStore"/>.
/// Una ruta por cada endpoint único de cada Server, apuntando a un cluster cuyas destinations son las
/// instancias online que lo ofrecen (filtradas a una sola si el endpoint tiene política "Preferred").
/// Si un endpoint no tiene ninguna instancia sana en este momento, no se registra ruta para él —
/// queda a cargo del fallback catch-all en Program.cs devolver 502 en vez del 404 genérico de YARP.
/// GetConfig() se vuelve a llamar automáticamente cada vez que el ChangeToken de <see cref="IServerStore"/>
/// se cancela (alta/baja, relectura de Swagger, cambio de política), así que siempre refleja el estado vivo.
/// </summary>
public sealed class GatewayProxyConfigProvider(IServerStore store) : IProxyConfigProvider
{
    public IProxyConfig GetConfig()
    {
        var servers = store.GetAllAsync().GetAwaiter().GetResult();
        var (routes, clusters) = Build(servers);
        return new Snapshot(routes, clusters, store.GetReloadToken());
    }

    private static (List<RouteConfig> Routes, List<ClusterConfig> Clusters) Build(IReadOnlyList<ServerEntry> servers)
    {
        var routes = new List<RouteConfig>();
        var clusters = new List<ClusterConfig>();

        foreach (var server in servers)
        {
            var slug = ServerSlug.Compute(server.Name);

            var byEndpoint = new Dictionary<(string Method, string Path), List<InstanceEntry>>();
            foreach (var instance in server.Instances)
            {
                foreach (var endpoint in instance.Endpoints)
                {
                    var key = (endpoint.Method, endpoint.Path);
                    if (!byEndpoint.TryGetValue(key, out var list))
                    {
                        list = [];
                        byEndpoint[key] = list;
                    }
                    list.Add(instance);
                }
            }

            foreach (var (key, instances) in byEndpoint)
            {
                var policy = server.EndpointPolicies.FirstOrDefault(p =>
                    string.Equals(p.Method, key.Method, StringComparison.OrdinalIgnoreCase) && p.Path == key.Path);

                var candidates = policy is { Mode: "Preferred", PreferredInstanceId: { } preferredId }
                    ? instances.Where(i => i.Id == preferredId)
                    : instances;

                var destinations = candidates
                    .Where(i => i.Online && !string.IsNullOrEmpty(i.BaseUrl))
                    .ToDictionary(i => i.Id, i => new DestinationConfig { Address = i.BaseUrl! });

                if (destinations.Count == 0) continue;

                var id = ComputeId(slug, key.Method, key.Path);

                clusters.Add(new ClusterConfig
                {
                    ClusterId = id,
                    LoadBalancingPolicy = "RoundRobin",
                    Destinations = destinations,
                });

                routes.Add(new RouteConfig
                {
                    RouteId = id,
                    ClusterId = id,
                    Match = new RouteMatch
                    {
                        Path = $"/{slug}{(key.Path.StartsWith('/') ? key.Path : "/" + key.Path)}",
                        Methods = [key.Method],
                    },
                    // Sin esto, YARP reenvía el path completo (incluido el prefijo /{slug} del
                    // gateway) a la instancia real, que nunca lo tiene — hay que sacarlo antes de
                    // anexar el BaseUrl de la instancia.
                    Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = $"/{slug}" }],
                    // Usado por el middleware de estadísticas (Program.cs) para saber a qué
                    // servidor/endpoint atribuir el status code de la respuesta.
                    Metadata = new Dictionary<string, string>
                    {
                        ["ServerName"] = server.Name,
                        ["Method"] = key.Method,
                        ["Path"] = key.Path,
                    },
                });
            }
        }

        return (routes, clusters);
    }

    private static string ComputeId(string slug, string method, string path)
    {
        var raw = $"{slug}:{method}:{path}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16];
    }

    private sealed class Snapshot(List<RouteConfig> routes, List<ClusterConfig> clusters, IChangeToken changeToken) : IProxyConfig
    {
        public IReadOnlyList<RouteConfig> Routes { get; } = routes;

        public IReadOnlyList<ClusterConfig> Clusters { get; } = clusters;

        public IChangeToken ChangeToken { get; } = changeToken;
    }
}
