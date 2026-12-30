namespace ApiGateway.Backend.Security;

/// <summary>
/// Valida credenciales de administrador. Hoy hardcodeada (admin/admin) a pedido explícito del
/// usuario ("por el momento") — más adelante esta interfaz va a conectar contra otro lugar real
/// para pedir permiso, sin que el resto del backend (ni el panel) tenga que cambiar.
/// </summary>
public interface IAdminAuthenticator
{
    Task<bool> ValidateAsync(string username, string password);
}
