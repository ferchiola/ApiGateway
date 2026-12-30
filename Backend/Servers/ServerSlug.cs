namespace ApiGateway.Backend.Servers;

/// <summary>Convierte el nombre de un Server en el prefijo de ruta que usa para sus endpoints proxied (ej. "Pet store" -> "pet-store").</summary>
internal static class ServerSlug
{
    public static readonly string[] ReservedWords = ["api", "gateway", "swagger"];

    public static string Compute(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = new string(chars);
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return slug.Trim('-');
    }
}
