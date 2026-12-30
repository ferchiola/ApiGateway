namespace ApiGateway.Backend.Security;

/// <summary>
/// Implementación temporal de <see cref="IAdminAuthenticator"/>: admin/admin a secas.
/// Reemplazar antes de exponer esto fuera de esta máquina.
/// </summary>
public sealed class HardcodedAdminAuthenticator : IAdminAuthenticator
{
    public Task<bool> ValidateAsync(string username, string password) =>
        Task.FromResult(username == "admin" && password == "admin");
}
