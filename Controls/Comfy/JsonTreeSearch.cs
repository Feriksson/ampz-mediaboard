namespace AmpzMediaBoard.Controls.Comfy;

/// <summary>
/// Búsqueda sobre un árbol JSON: un nodo coincide si su NOMBRE o su valor primitivo (el texto de un string,
/// un número o literal tal cual) contiene la consulta, sin importar mayúsculas. Las posiciones de array y
/// los rótulos no se buscan (un rótulo sale de un valor hijo, que coincide por su cuenta). Coincidencias en
/// orden de documento. Portado de ampz-mediatagger.
/// </summary>
public sealed class JsonTreeSearch
{
    private JsonTreeSearch(string query, IReadOnlyList<JsonTreeNode> matches)
    {
        Query = query;
        Matches = matches;
    }

    public static JsonTreeSearch Empty { get; } = new(string.Empty, []);

    public string Query { get; }

    public IReadOnlyList<JsonTreeNode> Matches { get; }

    /// <summary>Índice de la coincidencia actual, o -1 antes del primer movimiento.</summary>
    public int CurrentIndex { get; private set; } = -1;

    public JsonTreeNode? Current => CurrentIndex >= 0 ? Matches[CurrentIndex] : null;

    /// <summary>"3 coincidencias", "2 de 3", "Sin coincidencias"; vacío sin consulta.</summary>
    public string Summary =>
        Query.Length == 0 ? string.Empty
        : Matches.Count == 0 ? "Sin coincidencias"
        : CurrentIndex < 0 ? (Matches.Count == 1 ? "1 coincidencia" : $"{Matches.Count:N0} coincidencias")
        : $"{CurrentIndex + 1:N0} de {Matches.Count:N0}";

    /// <summary>Busca bajo <paramref name="roots"/> (incluidas); una consulta en blanco no encuentra nada.</summary>
    public static JsonTreeSearch Run(IEnumerable<JsonTreeNode> roots, string? query)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return Empty;

        var matches = roots.SelectMany(root => root.DescendantsAndSelf()).Where(node => IsMatch(node, trimmed)).ToList();
        return new JsonTreeSearch(trimmed, matches);
    }

    public static bool IsMatch(JsonTreeNode node, string query) =>
        (node.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (node.SearchableValue?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>A la siguiente (después de la última, la primera); null sin coincidencias.</summary>
    public JsonTreeNode? Next()
    {
        if (Matches.Count == 0) return null;
        CurrentIndex = (CurrentIndex + 1) % Matches.Count;
        return Current;
    }

    /// <summary>A la anterior (antes de la primera, o desde el comienzo, la última); null sin coincidencias.</summary>
    public JsonTreeNode? Previous()
    {
        if (Matches.Count == 0) return null;
        CurrentIndex = CurrentIndex <= 0 ? Matches.Count - 1 : CurrentIndex - 1;
        return Current;
    }
}
