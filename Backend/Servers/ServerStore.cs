using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Primitives;

namespace ApiGateway.Backend.Servers;

/// <summary>
/// Guarda los servidores (y las instancias de cada uno) en el propio appsettings.json del backend
/// (sección "Servers"), a pedido explícito del usuario — se lee entero una vez al arrancar, se
/// mantiene en memoria, y cada cambio reescribe el archivo completo de forma atómica (escribe a un
/// .tmp y mueve encima) preservando el resto de las secciones (Logging, etc.).
/// </summary>
public sealed class ServerStore : IServerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] ValidModes = ["RoundRobin", "Preferred"];

    private readonly string _appSettingsPath;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ServerStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ServerEntry> _servers;
    private CancellationTokenSource _reloadCts = new();

    public ServerStore(IWebHostEnvironment environment, IHttpClientFactory httpClientFactory, ILogger<ServerStore> logger)
    {
        _appSettingsPath = Path.Combine(environment.ContentRootPath, "appsettings.json");
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _servers = LoadFromDisk();
    }

    public Task<IReadOnlyList<ServerEntry>> GetAllAsync() => Task.FromResult<IReadOnlyList<ServerEntry>>(_servers);

    public Task<ServerEntry?> GetAsync(string serverName) =>
        Task.FromResult(FindServer(serverName));

    public IChangeToken GetReloadToken() => new CancellationChangeToken(_reloadCts.Token);

    public async Task<ServerEntry> AddServerAsync(string name, string? note)
    {
        await _gate.WaitAsync();
        try
        {
            if (FindServer(name) is not null)
            {
                throw new InvalidOperationException($"Ya existe un servidor llamado '{name}'.");
            }

            var slug = ServerSlug.Compute(name);
            if (string.IsNullOrEmpty(slug) || ServerSlug.ReservedWords.Contains(slug))
            {
                throw new InvalidOperationException($"El nombre '{name}' no es válido para un servidor (genera un prefijo de ruta reservado).");
            }
            if (_servers.Any(s => ServerSlug.Compute(s.Name) == slug))
            {
                throw new InvalidOperationException($"Ya existe un servidor cuyo nombre genera el mismo prefijo de ruta ('{slug}').");
            }

            var entry = new ServerEntry { Name = name, Note = note };
            _servers = [.. _servers, entry];
            await PersistAsync(CancellationToken.None);
            SignalConfigChanged();

            _logger.LogInformation("Servidor '{Name}' dado de alta.", name);
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteServerAsync(string name)
    {
        await _gate.WaitAsync();
        try
        {
            var remaining = _servers.Where(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (remaining.Count == _servers.Count) return false;

            _servers = remaining;
            await PersistAsync(CancellationToken.None);
            SignalConfigChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<InstanceEntry?> AddInstanceAsync(string serverName, string? instanceName, string swaggerUrl, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var serverIndex = _servers.FindIndex(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (serverIndex < 0) return null;

            var discovery = await FetchDiscoveryAsync(swaggerUrl, cancellationToken);
            var instance = new InstanceEntry
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = instanceName,
                SwaggerUrl = swaggerUrl,
                BaseUrl = discovery?.BaseUrl,
                Online = discovery is not null,
                LastCheckedUtc = DateTimeOffset.UtcNow,
                LastEndpointsRefreshUtc = discovery is not null ? DateTimeOffset.UtcNow : null,
                Endpoints = discovery?.Endpoints ?? [],
            };

            var server = _servers[serverIndex];
            var updatedServer = server with { Instances = [.. server.Instances, instance] };
            var newList = _servers.ToList();
            newList[serverIndex] = updatedServer;
            _servers = newList;
            await PersistAsync(cancellationToken);
            SignalConfigChanged();

            _logger.LogInformation(
                "Instancia '{InstanceId}' agregada a '{ServerName}' ({SwaggerUrl}) — {EndpointCount} endpoints encontrados.",
                instance.Id, serverName, swaggerUrl, instance.Endpoints.Count);

            return instance;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<InstanceEntry?> RefreshInstanceEndpointsAsync(string serverName, string instanceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var serverIndex = _servers.FindIndex(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (serverIndex < 0) return null;

            var server = _servers[serverIndex];
            var instanceIndex = server.Instances.FindIndex(i => i.Id == instanceId);
            if (instanceIndex < 0) return null;

            var existing = server.Instances[instanceIndex];
            var discovery = await FetchDiscoveryAsync(existing.SwaggerUrl, cancellationToken);

            var updated = existing with
            {
                Online = discovery is not null,
                LastCheckedUtc = DateTimeOffset.UtcNow,
                BaseUrl = discovery?.BaseUrl ?? existing.BaseUrl,
                Endpoints = discovery?.Endpoints ?? existing.Endpoints,
                LastEndpointsRefreshUtc = discovery is not null ? DateTimeOffset.UtcNow : existing.LastEndpointsRefreshUtc,
            };

            var newInstances = server.Instances.ToList();
            newInstances[instanceIndex] = updated;
            var newList = _servers.ToList();
            newList[serverIndex] = server with { Instances = newInstances };
            _servers = newList;
            await PersistAsync(cancellationToken);
            SignalConfigChanged();

            if (discovery is null)
            {
                _logger.LogWarning("No se pudo releer el Swagger de la instancia '{InstanceId}' ({ServerName}) — se conserva la última lista conocida.", instanceId, serverName);
            }
            else
            {
                _logger.LogInformation("Endpoints de la instancia '{InstanceId}' ({ServerName}) releídos — {EndpointCount} encontrados.", instanceId, serverName, discovery.Endpoints.Count);
            }

            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkInstanceOnlineStatusAsync(string serverName, string instanceId, bool online, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var serverIndex = _servers.FindIndex(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (serverIndex < 0) return;

            var server = _servers[serverIndex];
            var instanceIndex = server.Instances.FindIndex(i => i.Id == instanceId);
            if (instanceIndex < 0) return;

            var existing = server.Instances[instanceIndex];
            var newInstances = server.Instances.ToList();

            if (existing.Online == online)
            {
                // Sólo actualizamos LastCheckedUtc sin disco de por medio en el caso sin cambios, para no reescribir en cada chequeo.
                newInstances[instanceIndex] = existing with { LastCheckedUtc = DateTimeOffset.UtcNow };
                var refreshedList = _servers.ToList();
                refreshedList[serverIndex] = server with { Instances = newInstances };
                _servers = refreshedList;
                return;
            }

            newInstances[instanceIndex] = existing with { Online = online, LastCheckedUtc = DateTimeOffset.UtcNow };
            var newList = _servers.ToList();
            newList[serverIndex] = server with { Instances = newInstances };
            _servers = newList;
            await PersistAsync(cancellationToken);
            SignalConfigChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteInstanceAsync(string serverName, string instanceId)
    {
        await _gate.WaitAsync();
        try
        {
            var serverIndex = _servers.FindIndex(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (serverIndex < 0) return false;

            var server = _servers[serverIndex];
            var remainingInstances = server.Instances.Where(i => i.Id != instanceId).ToList();
            if (remainingInstances.Count == server.Instances.Count) return false;

            var newList = _servers.ToList();
            newList[serverIndex] = server with { Instances = remainingInstances };
            _servers = newList;
            await PersistAsync(CancellationToken.None);
            SignalConfigChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ServerEntry?> SetEndpointPolicyAsync(string serverName, string method, string path, string mode, string? preferredInstanceId, CancellationToken cancellationToken = default)
    {
        if (!ValidModes.Contains(mode))
        {
            throw new ArgumentException($"Modo inválido '{mode}' — debe ser 'RoundRobin' o 'Preferred'.", nameof(mode));
        }
        if (mode == "Preferred" && string.IsNullOrWhiteSpace(preferredInstanceId))
        {
            throw new ArgumentException("Falta indicar la instancia preferida.", nameof(preferredInstanceId));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var serverIndex = _servers.FindIndex(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (serverIndex < 0) return null;

            var server = _servers[serverIndex];
            var policies = server.EndpointPolicies
                .Where(p => !(string.Equals(p.Method, method, StringComparison.OrdinalIgnoreCase) && p.Path == path))
                .Append(new EndpointRoutingPolicy
                {
                    Method = method,
                    Path = path,
                    Mode = mode,
                    PreferredInstanceId = mode == "Preferred" ? preferredInstanceId : null,
                })
                .ToList();

            var updatedServer = server with { EndpointPolicies = policies };
            var newList = _servers.ToList();
            newList[serverIndex] = updatedServer;
            _servers = newList;
            await PersistAsync(cancellationToken);
            SignalConfigChanged();

            return updatedServer;
        }
        finally
        {
            _gate.Release();
        }
    }

    private ServerEntry? FindServer(string name) =>
        _servers.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    private void SignalConfigChanged()
    {
        var previous = Interlocked.Exchange(ref _reloadCts, new CancellationTokenSource());
        previous.Cancel();
    }

    private async Task<SwaggerDiscoveryResult?> FetchDiscoveryAsync(string swaggerUrl, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(nameof(ServerStore));
        return await SwaggerEndpointFetcher.TryFetchAsync(client, swaggerUrl, cancellationToken);
    }

    private List<ServerEntry> LoadFromDisk()
    {
        if (!File.Exists(_appSettingsPath)) return [];

        try
        {
            var json = File.ReadAllText(_appSettingsPath);
            var root = JsonNode.Parse(json);
            var serversNode = root?["Servers"];
            if (serversNode is null) return [];

            return JsonSerializer.Deserialize<List<ServerEntry>>(serversNode.ToJsonString()) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "No se pudo leer la sección 'Servers' de appsettings.json — se arranca con una lista vacía.");
            return [];
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        JsonNode root;
        if (File.Exists(_appSettingsPath))
        {
            var existingJson = await File.ReadAllTextAsync(_appSettingsPath, cancellationToken);
            root = JsonNode.Parse(existingJson) ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        root["Servers"] = JsonSerializer.SerializeToNode(_servers, JsonOptions);

        var tempPath = _appSettingsPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, root.ToJsonString(JsonOptions), cancellationToken);
        File.Move(tempPath, _appSettingsPath, overwrite: true);
    }
}
