using ApiGateway.Backend.Security;
using ApiGateway.Backend.Servers;
using ApiGateway.Backend.Stats;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSingleton<IAdminAuthenticator, HardcodedAdminAuthenticator>();

builder.Services.AddHttpClient();
builder.Services.AddSingleton<IServerStore, ServerStore>();
builder.Services.AddHostedService<ServerHealthMonitor>();

builder.Services.AddSingleton<IStatsStore, StatsStore>();
builder.Services.AddHostedService<StatsFlusher>();

// El proxy en sí: YARP con una config dinámica construida a partir de IServerStore (ver
// GatewayProxyConfigProvider) — se recarga sola cada vez que cambia algo relevante, sin reiniciar.
builder.Services.AddReverseProxy();
builder.Services.AddSingleton<IProxyConfigProvider, GatewayProxyConfigProvider>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Interfaz de pruebas (Swagger UI) sobre el catálogo dinámico del propio gateway.
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/gateway/openapi.json", "API Gateway");
    options.RoutePrefix = "swagger";
});

app.UseHttpsRedirection();

// El gateway en sí no tiene UI propia — la raíz manda al panel, que ya resuelve login vs. home
// según si hay sesión activa (AuthorizeRouteView + RedirectToLogin en el lado del panel).
app.MapGet("/", (IConfiguration configuration) => Results.Redirect(configuration["Panel:BaseUrl"]!));

app.MapPost("/api/auth/login", async (LoginRequest request, IAdminAuthenticator authenticator) =>
{
    var valid = await authenticator.ValidateAsync(request.Username, request.Password);
    return valid ? Results.Ok() : Results.Unauthorized();
});

app.MapGet("/api/servers", async (IServerStore store) => Results.Ok(await store.GetAllAsync()));

app.MapPost("/api/servers", async (CreateServerRequest request, IServerStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name))
    {
        return Results.BadRequest("Se requiere un nombre.");
    }

    try
    {
        var entry = await store.AddServerAsync(request.Name.Trim(), string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim());
        return Results.Created($"/api/servers/{entry.Name}", entry);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(ex.Message);
    }
});

app.MapDelete("/api/servers/{name}", async (string name, IServerStore store) =>
{
    var deleted = await store.DeleteServerAsync(name);
    return deleted ? Results.NoContent() : Results.NotFound();
});

app.MapPost("/api/servers/{name}/instances", async (string name, CreateInstanceRequest request, IServerStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.SwaggerUrl))
    {
        return Results.BadRequest("Se requiere la URL de Swagger.");
    }

    var instanceName = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim();
    var instance = await store.AddInstanceAsync(name, instanceName, request.SwaggerUrl.Trim());
    return instance is null ? Results.NotFound($"No existe el servidor '{name}'.") : Results.Ok(instance);
});

app.MapPost("/api/servers/{name}/instances/{instanceId}/refresh", async (string name, string instanceId, IServerStore store) =>
{
    var instance = await store.RefreshInstanceEndpointsAsync(name, instanceId);
    return instance is null ? Results.NotFound() : Results.Ok(instance);
});

app.MapDelete("/api/servers/{name}/instances/{instanceId}", async (string name, string instanceId, IServerStore store) =>
{
    var deleted = await store.DeleteInstanceAsync(name, instanceId);
    return deleted ? Results.NoContent() : Results.NotFound();
});

app.MapPut("/api/servers/{name}/endpoints/policy", async (string name, SetEndpointPolicyRequest request, IServerStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Method) || string.IsNullOrWhiteSpace(request.Path))
    {
        return Results.BadRequest("Se requiere método y path del endpoint.");
    }

    try
    {
        var updated = await store.SetEndpointPolicyAsync(name, request.Method, request.Path, request.Mode, request.PreferredInstanceId);
        return updated is null ? Results.NotFound($"No existe el servidor '{name}'.") : Results.Ok(updated);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapGet("/api/stats", async (string? date, IStatsStore stats) =>
{
    var targetDate = string.IsNullOrWhiteSpace(date) ? DateTimeOffset.UtcNow.ToString("yyyy-MM-dd") : date;
    return Results.Ok(await stats.GetForDateAsync(targetDate));
});

app.MapGet("/api/stats/dates", async (IStatsStore stats) => Results.Ok(await stats.GetAvailableDatesAsync()));

// Catálogo dinámico del propio gateway — se arma de cero en cada pedido a partir del estado actual
// en memoria, así que cualquier alta/baja o relectura de Swagger se ve reflejada sin reiniciar nada.
app.MapGet("/gateway/openapi.json", async (IServerStore store) =>
    Results.Json(GatewayOpenApiBuilder.Build(await store.GetAllAsync())));

// El proxy real: una ruta YARP por cada endpoint único con al menos una instancia sana ahora mismo
// (ver GatewayProxyConfigProvider). Se recarga sola, sin reiniciar, cada vez que cambia algo relevante.
// El pipeline propio (proxyPipeline.Use) registra, después de cada pedido reenviado, el status code
// devuelto — atribuido al servidor/endpoint/instancia vía el Metadata de la ruta y el destino elegido.
var statsStore = app.Services.GetRequiredService<IStatsStore>();
app.MapReverseProxy(proxyPipeline =>
{
    proxyPipeline.Use(async (context, next) =>
    {
        await next();

        var metadata = context.GetReverseProxyFeature()?.Route?.Config?.Metadata;
        if (metadata is not null &&
            metadata.TryGetValue("ServerName", out var serverName) &&
            metadata.TryGetValue("Method", out var method) &&
            metadata.TryGetValue("Path", out var path))
        {
            var instanceId = context.GetReverseProxyFeature()?.ProxiedDestination?.DestinationId ?? "unknown";
            statsStore.Record(serverName, instanceId, method, path, context.Response.StatusCode);
        }
    });
});

// Fallback cuando no hubo match arriba: distingue "el endpoint existe pero nadie puede atenderlo
// ahora" (502) de "esto no es un endpoint conocido de ningún servidor" (404) — evita depender del
// código de estado que YARP elegiría por su cuenta ante un cluster sin destinations.
app.Map("/{slug}/{**rest}", async (HttpContext context, string slug, string? rest, IServerStore store) =>
{
    var servers = await store.GetAllAsync();
    var server = servers.FirstOrDefault(s => ServerSlug.Compute(s.Name) == slug);
    if (server is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var incomingPath = "/" + (rest ?? "");
    var method = context.Request.Method;

    var exists = server.Instances
        .SelectMany(i => i.Endpoints)
        .Any(e => string.Equals(e.Method, method, StringComparison.OrdinalIgnoreCase) && EndpointTemplateMatcher.Matches(e.Path, incomingPath));

    if (!exists)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.StatusCode = StatusCodes.Status502BadGateway;
    await context.Response.WriteAsJsonAsync(new { error = "No hay ninguna instancia disponible para este endpoint en este momento." });
});

app.Run();

internal sealed record LoginRequest(string Username, string Password);

internal sealed record CreateServerRequest(string Name, string? Note);

internal sealed record CreateInstanceRequest(string? Name, string SwaggerUrl);

internal sealed record SetEndpointPolicyRequest(string Method, string Path, string Mode, string? PreferredInstanceId);
