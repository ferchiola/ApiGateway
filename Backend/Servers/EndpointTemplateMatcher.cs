namespace ApiGateway.Backend.Servers;

/// <summary>Compara una ruta concreta contra un template OpenAPI tipo "/pet/{petId}" (segmento por segmento, {x} = comodín de un solo segmento).</summary>
internal static class EndpointTemplateMatcher
{
    public static bool Matches(string template, string concrete)
    {
        var templateSegments = template.Trim('/').Split('/');
        var concreteSegments = concrete.Trim('/').Split('/');
        if (templateSegments.Length != concreteSegments.Length) return false;

        for (var i = 0; i < templateSegments.Length; i++)
        {
            var segment = templateSegments[i];
            if (segment.StartsWith('{') && segment.EndsWith('}')) continue;
            if (!string.Equals(segment, concreteSegments[i], StringComparison.Ordinal)) return false;
        }

        return true;
    }
}
