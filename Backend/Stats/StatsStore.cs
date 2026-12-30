using System.Collections.Concurrent;
using System.Text.Json;

namespace ApiGateway.Backend.Stats;

/// <summary>
/// Contador en memoria por (día UTC, servidor, instancia, método, path, status code) — se acumula en
/// cada pedido proxied (<see cref="Record"/>, sin tocar disco) y se vuelca entero a <c>stats.json</c>
/// cada cierto tiempo vía <see cref="FlushAsync"/> (llamado por <c>StatsFlusher</c>), podando filas
/// más viejas que <see cref="RetentionDays"/> en cada volcado. Archivo separado de appsettings.json
/// — eso es configuración, esto es telemetría.
/// </summary>
public sealed class StatsStore : IStatsStore
{
    private const int RetentionDays = 30;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _statsPath;
    private readonly ILogger<StatsStore> _logger;
    private readonly ConcurrentDictionary<StatKey, long> _counts = new();

    public StatsStore(IWebHostEnvironment environment, ILogger<StatsStore> logger)
    {
        _statsPath = Path.Combine(environment.ContentRootPath, "stats.json");
        _logger = logger;
        LoadFromDisk();
    }

    public void Record(string serverName, string instanceId, string method, string path, int statusCode)
    {
        var date = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        var key = new StatKey(date, serverName, instanceId, method, path, statusCode);
        _counts.AddOrUpdate(key, 1, (_, existing) => existing + 1);
    }

    public Task<IReadOnlyList<EndpointStatusStat>> GetForDateAsync(string date)
    {
        var result = _counts
            .Where(kvp => kvp.Key.Date == date)
            .Select(kvp => ToStat(kvp.Key, kvp.Value))
            .ToList();
        return Task.FromResult<IReadOnlyList<EndpointStatusStat>>(result);
    }

    public Task<IReadOnlyList<string>> GetAvailableDatesAsync()
    {
        var dates = _counts.Keys.Select(k => k.Date).Distinct().OrderDescending(StringComparer.Ordinal).ToList();
        return Task.FromResult<IReadOnlyList<string>>(dates);
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays).ToString("yyyy-MM-dd");
        foreach (var key in _counts.Keys)
        {
            if (string.CompareOrdinal(key.Date, cutoff) < 0)
            {
                _counts.TryRemove(key, out _);
            }
        }

        var entries = _counts.Select(kvp => ToStat(kvp.Key, kvp.Value)).ToList();

        var tempPath = _statsPath + ".tmp";
        var json = JsonSerializer.Serialize(new StatsFile { Entries = entries }, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, _statsPath, overwrite: true);
    }

    private static EndpointStatusStat ToStat(StatKey key, long count) => new()
    {
        Date = key.Date,
        ServerName = key.ServerName,
        InstanceId = key.InstanceId,
        Method = key.Method,
        Path = key.Path,
        StatusCode = key.StatusCode,
        Count = count,
    };

    private void LoadFromDisk()
    {
        if (!File.Exists(_statsPath)) return;

        try
        {
            var json = File.ReadAllText(_statsPath);
            var file = JsonSerializer.Deserialize<StatsFile>(json);
            if (file?.Entries is null) return;

            foreach (var entry in file.Entries)
            {
                var key = new StatKey(entry.Date, entry.ServerName, entry.InstanceId, entry.Method, entry.Path, entry.StatusCode);
                _counts[key] = entry.Count;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "No se pudo leer stats.json — se arranca sin histórico.");
        }
    }

    private readonly record struct StatKey(string Date, string ServerName, string InstanceId, string Method, string Path, int StatusCode);

    private sealed record StatsFile
    {
        public List<EndpointStatusStat> Entries { get; init; } = [];
    }
}
