using System.Net.Http.Json;
using System.Security.Claims;
using ApiGateway.Components;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// El panel no valida credenciales ni guarda configuración por su cuenta — todo eso vive en el
// backend. Acá sólo se llama a su API y, si la valida, se mantiene la sesión del panel con una
// cookie (Blazor Server necesita algo así para saber quién está del otro lado del circuito).
builder.Services.AddHttpClient("Backend", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Backend:BaseUrl"]!);
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Login/logout como endpoints HTTP comunes, no parte del circuito de Blazor: SignInAsync/
// SignOutAsync escriben el header Set-Cookie, algo que no se puede hacer a mitad de una conexión
// de SignalR ya establecida. "/account/..." y no "/login" a secas porque la página Login.razor ya
// vive en "/login" y Blazor le agrega su propio manejador de POST a esa misma ruta — compartir el
// path con un endpoint explícito tira AmbiguousMatchException.
app.MapPost("/account/login", async (HttpContext context, IHttpClientFactory httpClientFactory) =>
{
    var form = await context.Request.ReadFormAsync();
    var username = form["username"].ToString();
    var password = form["password"].ToString();

    var backend = httpClientFactory.CreateClient("Backend");

    HttpResponseMessage response;
    try
    {
        response = await backend.PostAsJsonAsync("/api/auth/login", new { username, password });
    }
    catch (HttpRequestException)
    {
        context.Response.Redirect("/login?error=backend");
        return;
    }

    if (!response.IsSuccessStatusCode)
    {
        context.Response.Redirect("/login?error=invalid");
        return;
    }

    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, username)], CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    context.Response.Redirect("/");
});

app.MapPost("/account/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    context.Response.Redirect("/login");
});

app.Run();
