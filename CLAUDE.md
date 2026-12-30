# CLAUDE.md

Contexto e instrucciones para Claude Code en este proyecto. Pensado para que alcance solo —
otra sesión de IA debería poder interactuar con este proyecto (consultar su API, entender su
modelo de datos, saber qué endpoints pegar) leyendo únicamente este archivo, sin tener que
rastrear el código fuente primero.

## Descripción

API Gateway con panel de administración. Dos proyectos separados: un panel Blazor Server (sin
estado ni configuración propia) y un backend Web API (.NET 10) que concentra toda la lógica —
alta de servidores/instancias, descubrimiento de endpoints vía Swagger, monitoreo de salud,
estadísticas diarias de status codes, y el proxy real de tráfico (YARP) con balanceo
configurable por endpoint.

Reconstruido de cero en diciembre 2026 (se borró una versión anterior más elaborada que no
convencía al usuario) — este `CLAUDE.md` documenta la versión nueva, construida paso a paso a
pedido explícito del usuario.

## Stack

- **Panel**: Blazor Server (.NET 10), un único proyecto flat (sin Razor Class Library — ver nota
  en Convenciones, dividirlo rompe `_framework/blazor.web.js`). Autenticación por cookie,
  credenciales validadas contra el Backend.
- **Backend**: ASP.NET Core Web API (.NET 10), Minimal APIs. YARP (`Yarp.ReverseProxy`) para el
  proxy real. Swashbuckle (`Swashbuckle.AspNetCore.SwaggerUI`, sólo el componente de UI) para la
  interfaz de pruebas sobre el catálogo propio.
- Sin base de datos — toda la configuración de servidores/instancias vive en el propio
  `Backend/appsettings.json` (sección `Servers`), leída/escrita con `System.Text.Json.Nodes.JsonNode`
  para no pisar el resto de las secciones. Las estadísticas viven aparte, en `Backend/stats.json`
  (ver sección propia más abajo) — es telemetría, no configuración, y por eso no comparte archivo.

## Puertos (desarrollo local)

- Backend: `http://localhost:5157`
- Panel: `http://localhost:5261`

Ambos deben estar corriendo para que el Panel funcione (llama al Backend por HTTP). Arrancar con
`dotnet run` en cada carpeta (ver Comandos útiles). No desplegado en ningún ambiente todavía — ver
Infraestructura más abajo.

## Arquitectura

### Panel (`Panel/`)

- No guarda ninguna configuración propia — todo lo pide al Backend por HTTP (`IHttpClientFactory`,
  cliente nombrado `"Backend"`, `BaseUrl` en `Panel/appsettings.json` → `Backend:BaseUrl`).
- Login hardcodeado por ahora (ver Backend) — el Panel sólo llama a `POST /api/auth/login` y, si es
  válido, arma una cookie de sesión propia (`CookieAuthenticationDefaults`). El Backend no sabe nada
  de esa cookie — es exclusiva de la sesión del Panel.
- Página `Servers.razor` (`/servers`, `@rendermode InteractiveServer`): alta/baja de servidores,
  alta/baja/refresh de instancias dentro de cada servidor, vista de endpoints únicos por servidor
  (expandible a qué instancias lo sirven), y el control de política de ruteo por endpoint
  (Round-robin / Instancia preferida) que llama a `PUT /api/servers/{name}/endpoints/policy`.
  Hace polling cada 15s (`PeriodicTimer`) para reflejar cambios de estado sin que el usuario refresque.
- Página `Stats.razor` (`/stats`): selector de fecha + tabla de estadísticas (servidor, instancia
  — resuelve el Id a su Name actual cruzando con `GET /api/servers` —, endpoint, status code
  coloreado por rango, cantidad), ordenada por status code descendente y luego cantidad
  descendente. Polling cada 20s.
- Estilo visual inspirado en un sitio corporativo (paleta roja `#e40a18`/negro, fuente Lato) — ver
  `Panel/wwwroot/app.css`.

### Backend — Servidores/Instancias (`Backend/Servers/`)

- **`ServerModels.cs`** — `ServerEntry` (Name + Note únicamente + lista de `Instances` +
  `EndpointPolicies`), `InstanceEntry` (Id estable, Name opcional, SwaggerUrl, **BaseUrl** real de la
  API, Online, timestamps, lista de `EndpointInfo`), `EndpointRoutingPolicy` (Method+Path+Mode
  `"RoundRobin"`/`"Preferred"`+PreferredInstanceId).
- **`SwaggerEndpointFetcher.cs`** — lee el documento Swagger/OpenAPI de una instancia y devuelve
  endpoints + **BaseUrl real**. El `BaseUrl` NO es la URL del swagger en sí (pueden vivir en hosts
  distintos) — se deduce de `servers[].url` (OpenAPI 3.x) o `host`+`basePath`+`schemes` (Swagger 2.0);
  si el documento no declara ninguno, cae al origen de la propia URL del swagger (limitación
  documentada en el código).
- **`ServerStore.cs`** (`IServerStore`) — única fuente de verdad en memoria, persiste a
  `appsettings.json` en cada mutación (temp file + `File.Move(overwrite: true)`, atómico). Expone
  `GetReloadToken()` (`IChangeToken`, cancelado y recreado en cada mutación) — es lo que dispara la
  recarga dinámica de la config de YARP, sin reiniciar el proceso.
  - Valida que el nombre de un servidor nuevo no colisione (por nombre exacto NI por slug) con otro
    existente, y que su slug no sea una palabra reservada (`api`, `gateway`, `swagger` — chocarían
    con rutas propias del Backend).
- **`ServerHealthMonitor.cs`** (`BackgroundService`) — poll cada 30s por instancia; si una instancia
  que estaba offline vuelve a responder, dispara automáticamente `RefreshInstanceEndpointsAsync`
  (no sólo marca online — relee swagger por si cambió mientras estuvo caída).
- **`GatewayOpenApiBuilder.cs`** — arma el documento OpenAPI que el propio gateway expone en
  `GET /gateway/openapi.json` (catálogo con los endpoints únicos de cada servidor, deduplicados
  entre instancias, bajo `/{slug-del-servidor}{path}`). Se reconstruye en cada pedido, sin cache.
  Swagger UI de prueba en `/swagger`.
- **`GatewayProxyConfigProvider.cs`** (`IProxyConfigProvider` de YARP) — arma rutas+clusters de YARP
  a partir del estado vivo de `IServerStore`. Una ruta por endpoint único con ≥1 instancia sana
  ahora mismo; el cluster usa sólo las instancias que cumplen la política del endpoint. Cada
  `RouteConfig` lleva `Metadata` (`ServerName`, `Method`, `Path`) — lo usa el middleware de
  estadísticas para saber a qué atribuir cada respuesta (ver más abajo).
  - **Política "RoundRobin" (default)**: el cluster incluye TODAS las instancias online que sirven
    ese endpoint — YARP reparte entre ellas.
  - **Política "Preferred"**: el cluster incluye **únicamente** la instancia elegida. **Es
    exclusiva, no un orden de prioridad con fallback** — confirmado explícitamente con el usuario
    (2026-12-30): si la instancia preferida se cae, el gateway NO reparte a las demás aunque estén
    online y sirvan el mismo endpoint. Directamente no hay destinos → no se registra ruta → cae en
    el fallback 502 (ver abajo), como si no hubiera ninguna instancia disponible. Si en algún
    momento se quiere un modelo "preferida con fallback a round-robin", es un cambio de diseño
    explícito, no el comportamiento actual.
  - Si un endpoint se queda sin instancias sanas, simplemente no se registra su ruta.
- **`EndpointTemplateMatcher.cs`** — matchea un path concreto contra un template OpenAPI tipo
  `/pet/{petId}` (segmento por segmento, usado sólo por el fallback 404/502, no por el proxy real).
- **`ServerSlug.cs`** — nombre de servidor → slug de ruta (ej. "Pet store" → "pet-store"),
  compartido por el catálogo, el proxy y la validación de alta.

### Backend — Estadísticas (`Backend/Stats/`)

- **`StatsModels.cs`** — `EndpointStatusStat` (Date "yyyy-MM-dd" UTC, ServerName, InstanceId,
  Method, Path, StatusCode, Count).
- **`StatsStore.cs`** (`IStatsStore`) — contador en memoria (`ConcurrentDictionary`) por
  (Date, ServerName, InstanceId, Method, Path, StatusCode). `Record(...)` sólo incrementa en
  memoria, no toca disco. `FlushAsync()` poda filas de más de 30 días (retención fija, decisión
  explícita del usuario) y reescribe `Backend/stats.json` entero (mismo patrón atómico que
  `appsettings.json`, pero archivo separado — eso es config, esto es telemetría).
- **`StatsFlusher.cs`** (`BackgroundService`) — llama a `FlushAsync()` cada 20s, y una última vez al
  apagar el proceso (best-effort).
- El `Path` guardado es el **template** OpenAPI (ej. `/pet/{petId}`), nunca la URL concreta con
  valores reales — si no, cada pedido generaría una fila nueva en vez de acumular en un contador.
- Sólo se registran pedidos que **llegaron a pasar por una instancia real** vía YARP — el 404/502
  del fallback no tiene una instancia concreta a la cual atribuirle el conteo, así que no entra acá.
- Enganchado en `Program.cs` dentro del pipeline propio de `MapReverseProxy(proxyPipeline => ...)`:
  un middleware que corre después de cada pedido reenviado, lee
  `context.GetReverseProxyFeature()?.Route?.Config?.Metadata` (ServerName/Method/Path) y
  `?.ProxiedDestination?.DestinationId` (InstanceId), y llama a `IStatsStore.Record(...)` con el
  `context.Response.StatusCode` resultante.

`Program.cs` — endpoints relevantes (ver referencia completa de API más abajo):
- `POST /api/auth/login`
- `GET/POST/DELETE /api/servers[...]`, instancias, políticas de ruteo
- `GET /api/stats`, `GET /api/stats/dates`
- `GET /gateway/openapi.json` + `GET /swagger`
- `MapReverseProxy()` + fallback `Map("/{slug}/{**rest}", ...)`
- `GET /` — redirige a `Panel:BaseUrl`

## Referencia completa de la API del Backend

Base: `http://localhost:5157` (desarrollo). Todo en JSON, sin autenticación propia (el login
hardcodeado sólo protege la sesión del Panel, no estos endpoints — están pensados para uso interno).

### Auth

- `POST /api/auth/login` — body `{ "username": string, "password": string }` → `200 OK` si
  admin/admin, `401` si no.

### Servidores

- `GET /api/servers` → `200` con array de `ServerEntry` (ver Modelo de datos).
- `POST /api/servers` — body `{ "name": string, "note": string? }` → `201 Created` con el
  `ServerEntry` nuevo (sin instancias). `400` si falta el nombre. `409 Conflict` si el nombre ya
  existe o su slug colisiona con otro servidor o con una palabra reservada (`api`/`gateway`/`swagger`).
- `DELETE /api/servers/{name}` → `204 No Content` o `404`.

### Instancias (dentro de un servidor)

- `POST /api/servers/{name}/instances` — body `{ "name": string?, "swaggerUrl": string }` →
  `200 OK` con la `InstanceEntry` creada (intenta leer el Swagger de inmediato; si falla, queda
  `online: false` y `endpoints: []`, no bloquea el alta). `400` si falta `swaggerUrl`. `404` si no
  existe el servidor.
- `POST /api/servers/{name}/instances/{instanceId}/refresh` → `200 OK` con la `InstanceEntry`
  actualizada (si el Swagger no responde, conserva los endpoints/BaseUrl anteriores). `404` si no
  existe el servidor o la instancia.
- `DELETE /api/servers/{name}/instances/{instanceId}` → `204` o `404`.

### Política de ruteo por endpoint

- `PUT /api/servers/{name}/endpoints/policy` — body
  `{ "method": string, "path": string, "mode": "RoundRobin"|"Preferred", "preferredInstanceId": string? }`
  → `200 OK` con el `ServerEntry` actualizado. `400` si falta method/path, o si `mode` es inválido,
  o si `mode: "Preferred"` sin `preferredInstanceId`. `404` si no existe el servidor. Ver semántica
  exacta (exclusiva, sin fallback) en la sección de Arquitectura de arriba.

### Catálogo del gateway

- `GET /gateway/openapi.json` → documento OpenAPI 3.0.1 armado al vuelo (sin cache) con los
  endpoints únicos de cada servidor bajo `/{slug}{path}`.
- `GET /swagger` → Swagger UI sobre ese documento.

### Estadísticas

- `GET /api/stats?date=yyyy-MM-dd` (query param opcional, default: hoy UTC) → array de
  `EndpointStatusStat` para esa fecha.
- `GET /api/stats/dates` → array de strings `"yyyy-MM-dd"` con datos disponibles, más reciente
  primero.

### El proxy en sí (tráfico real)

- Cualquier método/ruta bajo `/{slug-del-servidor}{path-del-endpoint}` — reenviado a una instancia
  real según la política configurada. Ej.: servidor "Pet store" (slug `pet-store`) con endpoint
  `GET /pet/findByStatus` → `GET http://localhost:5157/pet-store/pet/findByStatus`.
- Respuestas posibles del propio gateway (no de la instancia real): `404` si el slug o el
  endpoint no existen; `502 Bad Gateway` si el endpoint existe pero ninguna instancia está sana
  ahora mismo (elegido explícitamente sobre 503).

## Modelo de datos (formas JSON reales)

### `ServerEntry` (tal como lo devuelve `GET /api/servers`)

```json
{
  "name": "Pet store",
  "note": "prueba",
  "instances": [
    {
      "id": "1aadf192",
      "name": "Net9",
      "swaggerUrl": "https://petstore.swagger.io/v2/swagger.json",
      "baseUrl": "https://petstore.swagger.io/v2",
      "online": true,
      "lastCheckedUtc": "2026-12-28T13:20:50.47Z",
      "lastEndpointsRefreshUtc": "2026-12-28T13:19:37.45Z",
      "endpoints": [ { "method": "GET", "path": "/pet/findByStatus" } ]
    }
  ],
  "endpointPolicies": [
    { "method": "GET", "path": "/pet/findByStatus", "mode": "RoundRobin", "preferredInstanceId": null }
  ]
}
```

### `EndpointStatusStat` (tal como lo devuelve `GET /api/stats`)

```json
{
  "date": "2026-12-28",
  "serverName": "Pet store",
  "instanceId": "1aadf192",
  "method": "GET",
  "path": "/pet/findByStatus",
  "statusCode": 200,
  "count": 1
}
```

## Comandos útiles

```
cd Backend && dotnet run     # http://localhost:5157
cd Panel && dotnet run       # http://localhost:5261
```

No hay tests automatizados todavía — toda la verificación hecha hasta ahora fue manual, vía `curl`
para el Backend y Playwright/Edge (headless, `playwright-core` sin descarga de browser propio)
para el Panel.

## Convenciones

- **El Panel es un único proyecto flat, sin Razor Class Library separada.** La versión anterior
  (borrada) dividía los componentes en una RCL referenciada por el host, y eso rompía la generación
  de `_framework/blazor.web.js` (el host nunca compilaba ningún `.razor` propio, así que MSBuild no
  generaba el static web asset del framework de Blazor). No repetir esa división.
- **Minimal API handlers**: nunca escribir un handler con un solo parámetro `HttpContext` que
  devuelva `Task<IResult>` — el compilador lo liga silenciosamente al overload `RequestDelegate`
  (`Task<IResult>` es-un `Task`) y el `IResult` devuelto se descarta sin error visible. Mutar
  `context.Response` directamente y devolver `Task` plano (ver `/account/login` y `/account/logout`
  en `Panel/Program.cs`, y el fallback 404/502 en `Backend/Program.cs`).
- **Rutas explícitas de API nunca deben compartir path con una página Blazor `@page`** — Blazor le
  agrega su propio manejador de POST a su propia ruta, y un endpoint explícito en el mismo path tira
  `AmbiguousMatchException`. Por eso `/account/login`, no `/login` a secas (la página vive en `/login`).
- **`@bind-Value` (o cualquier `@bind` sobre un componente `InputBase<T>` como `InputText`) no puede
  apuntar a una expresión que incluya una llamada a método** (ej.
  `@bind-Value="GetModel(x).Campo"`) — `InputBase.NameAttributeValue` intenta formatear esa
  expresión para el atributo HTML `name` y tira `InvalidOperationException: Method calls cannot be
  formatted`, tumbando el circuito entero. Resolver sacando el resultado del método a una variable
  local primero (`@{ var modelo = GetModel(x); }`) y bindear a `modelo.Campo`.
- **YARP necesita un transform `PathRemovePrefix` explícito** — sin él, reenvía el path completo
  entrante (incluido el prefijo `/{slug}` propio del gateway) a la instancia real, que nunca lo tiene
  y responde 404. Ver `GatewayProxyConfigProvider.Build()`.
- Todo lo relativo a servidores/instancias/políticas de ruteo se persiste **únicamente** en
  `Backend/appsettings.json`; las estadísticas en `Backend/stats.json` — el Panel no guarda nada
  (pedido explícito del usuario desde el arranque del proyecto).

## Deploy

No desplegado todavía — sigue en desarrollo local (`dotnet run` en ambos proyectos). Falta definir
IIS/subdominio/puerto cuando el usuario pida provisionarlo (ver `/provision` en la raíz de Claude/).

## Infraestructura del proyecto

Sin provisionar todavía — no tiene sitio IIS, base MSSQL ni subdominio asignado en ningún ambiente.
Cuando se decida publicarlo, seguir la convención de nombres del `CLAUDE.md` raíz (sitio/base deben
llamarse `ApiGateway`, igual que esta carpeta).

## Notas

- Login hardcodeado admin/admin por pedido explícito del usuario ("por el momento") — ya está
  detrás de `IAdminAuthenticator` para poder cambiar la fuente de autenticación sin tocar el resto
  del código el día que haga falta.
- La política de ruteo por endpoint (`RoundRobin`/`Preferred`) fue decisión explícita del usuario
  (no la propuesta inicial de Claude, que era sólo round-robin fijo) — ver respuesta a la pregunta
  de balanceo del 2026-12-28. Su semántica exacta (exclusiva, sin fallback) fue confirmada
  explícitamente el 2026-12-30 — ver Arquitectura arriba antes de "mejorarla" con fallback sin que
  el usuario lo pida.
- Si todas las instancias de un endpoint están offline, el gateway responde **502 Bad Gateway**
  (elegido explícitamente por el usuario sobre 503) — ver el fallback manual en `Program.cs`, no es
  el comportamiento default de YARP.
- Retención de estadísticas: 30 días fijos, decisión explícita del usuario (2026-12-28) después de
  pedir ver la estructura del archivo antes de decidir.
