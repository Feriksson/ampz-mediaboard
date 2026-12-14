using System.Text.Json;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Un campo FIJADO del grafo Prompt (API) de ComfyUI: <c>KSampler › sampler_name</c>.
///
/// ⚠ La identidad es (class_type del nodo, nombre del input), NUNCA una ruta JSON: los ids de nodo
/// ("3", "17") y el orden cambian de un workflow a otro, y lo que el usuario quiere comparar entre
/// medias de métodos distintos es "el sampler", no "el input del nodo 3". Tampoco entra el título
/// (<c>_meta.title</c>): es un apodo que cada workflow pone a gusto.
/// </summary>
public readonly record struct ComfyFieldKey(string Node, string Input)
{
    public override string ToString() => $"{Node} › {Input}";
}

/// <summary>Un campo fijado resuelto sobre UNA media: la etiqueta a mostrar y sus valores (uno por nodo que lo tiene).</summary>
public sealed record ComfyFieldValue(ComfyFieldKey Key, string Label, IReadOnlyList<string> Values)
{
    /// <summary>"steps: 20 / 8": varios nodos de la misma clase muestran todos sus valores.</summary>
    public string Text => $"{Label}: {string.Join(" / ", Values)}";
}

/// <summary>
/// Reglas PURAS de los campos fijados: cuándo un input se puede fijar, cómo se resuelve su valor en
/// un grafo Prompt (siguiendo links), cómo se etiqueta, y la normalización de la lista que se guarda.
/// </summary>
public static class ComfyFields
{
    /// <summary>Hasta cuántos saltos se sigue un link buscando el valor literal (nodos primitivos / de seed).</summary>
    public const int MaxLinkHops = 2;

    /// <summary>
    /// ¿Es un LINK del grafo API? ComfyUI los escribe como <c>["id_del_nodo", slot]</c>: un array de dos,
    /// con el id como STRING y el slot entero. ⚠ Un id numérico NO cuenta: <c>[4, 1]</c> es tan probable
    /// que sea un literal (un par de enteros de un nodo custom) como un link, y el API de ComfyUI siempre
    /// serializa los ids como string. Todo lo demás es un literal.
    /// </summary>
    public static bool IsLink(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2 &&
        value[0].ValueKind == JsonValueKind.String &&
        value[1].ValueKind == JsonValueKind.Number && value[1].TryGetInt32(out _);

    /// <summary>Un input se puede fijar si es un literal (un link no tiene valor propio en ese nodo).</summary>
    public static bool IsPickable(JsonElement value) => !IsLink(value);

    /// <summary>
    /// El valor compacto, en una línea: el texto de un string (los saltos pasan a espacio), un número o
    /// literal tal como está escrito, y un objeto/array como JSON compacto.
    /// </summary>
    public static string Format(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => (value.GetString() ?? string.Empty).ReplaceLineEndings(" "),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => value.GetRawText(),
    };

    /// <summary>
    /// Las etiquetas: el nombre del input a secas, o <c>Nodo › input</c> cuando hay otro campo fijado
    /// con el MISMO nombre de input (si no, "seed: 1" y "seed: 2" no se distinguirían).
    /// </summary>
    public static string Label(ComfyFieldKey key, IReadOnlyList<ComfyFieldKey> picks) =>
        picks.Count(p => string.Equals(p.Input, key.Input, StringComparison.Ordinal)) > 1 ? key.ToString() : key.Input;

    /// <summary>
    /// Los campos fijados que esta media TIENE, en el orden de la lista; los que no aparecen en su grafo
    /// no se devuelven (la media no muestra nada para ellos). Grafo ilegible = nada.
    /// </summary>
    public static IReadOnlyList<ComfyFieldValue> Resolve(string? promptJson, IReadOnlyList<ComfyFieldKey> picks)
    {
        if (promptJson is null || picks.Count == 0) return [];
        using var document = ComfyJson.TryParse(promptJson, out _);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root) return [];

        // Nodos ordenados por id NUMÉRICO cuando se puede ("3" antes que "10"): el orden de los valores
        // tiene que ser estable entre medias del mismo workflow, no el de escritura del JSON.
        var nodes = root.EnumerateObject()
            .Where(n => n.Value.ValueKind == JsonValueKind.Object)
            .OrderBy(n => long.TryParse(n.Name, out var id) ? id : long.MaxValue)
            .ThenBy(n => n.Name, StringComparer.Ordinal)
            .ToList();

        var result = new List<ComfyFieldValue>();
        foreach (var key in picks)
        {
            var values = new List<string>();
            foreach (var node in nodes)
            {
                if (ClassType(node.Value) != key.Node || !TryInput(node.Value, key.Input, out var value)) continue;
                values.Add(IsLink(value) ? FollowLink(root, value, key.Input, MaxLinkHops) : Format(value));
            }
            if (values.Count > 0) result.Add(new ComfyFieldValue(key, Label(key, picks), values));
        }
        return result;
    }

    /// <summary>
    /// Mejor esfuerzo para un input que es un LINK: el valor está en otro nodo (un primitivo, un nodo de
    /// seed, un "Int"…). En el nodo apuntado se toma, en este orden: el input literal con el MISMO
    /// nombre; si no, su ÚNICO input literal; si no tiene literales y tiene un único link, se sigue ese
    /// (hasta <paramref name="hops"/> saltos). Si nada de eso es inequívoco: <c>→ nodo N</c> — mejor decir
    /// de dónde sale que inventar cuál de varios valores es "el" valor.
    /// </summary>
    private static string FollowLink(JsonElement root, JsonElement link, string inputName, int hops)
    {
        var id = link[0].GetString() ?? string.Empty;
        var pointer = $"→ nodo {id}";
        if (hops <= 0 || !root.TryGetProperty(id, out var target) || target.ValueKind != JsonValueKind.Object ||
            !target.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Object)
            return pointer;

        if (inputs.TryGetProperty(inputName, out var same) && !IsLink(same)) return Format(same);

        var literals = inputs.EnumerateObject().Where(i => !IsLink(i.Value)).ToList();
        if (literals.Count == 1) return Format(literals[0].Value);
        if (literals.Count == 0)
        {
            var links = inputs.EnumerateObject().Where(i => IsLink(i.Value)).ToList();
            if (links.Count == 1) return FollowLink(root, links[0].Value, inputName, hops - 1);
        }
        return pointer;
    }

    /// <summary>El class_type de un nodo del grafo API, o null.</summary>
    public static string? ClassType(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("class_type", out var c) &&
        c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } text ? text : null;

    private static bool TryInput(JsonElement node, string name, out JsonElement value)
    {
        value = default;
        return node.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Object &&
               inputs.TryGetProperty(name, out value);
    }

    /// <summary>
    /// La lista como se guarda y se compara: sin entradas vacías, sin repetidos (gana la primera), en el
    /// orden en que se fijaron. ⚠ La MISMA función al fijar, al escribir y al normalizar lo leído.
    /// </summary>
    public static IReadOnlyList<ComfyFieldKey> Normalize(IEnumerable<ComfyFieldKey>? keys)
    {
        var result = new List<ComfyFieldKey>();
        foreach (var k in keys ?? [])
        {
            if (string.IsNullOrWhiteSpace(k.Node) || string.IsNullOrWhiteSpace(k.Input)) continue;
            var clean = new ComfyFieldKey(k.Node.Trim(), k.Input.Trim());
            if (!result.Contains(clean)) result.Add(clean);
        }
        return result;
    }
}

/// <summary>
/// La lista de campos fijados del DOCUMENTO abierto (una para todo el <c>.mboard</c>, como el intervalo
/// del slideshow). La escribe MainWindow al abrir / "Nuevo" y la cambia el explorador al tildar.
///
/// ⚠ Estática con un evento estático, y por eso con UNA regla: al <see cref="Changed"/> se cuelgan SOLO
/// objetos que viven lo que el proceso (MainWindow) o que se descuelgan al cerrarse (el explorador en
/// su Closed). Las vistas de los sectores NO se cuelgan: se rearman recorriendo el árbol visual
/// (<c>SectorView.RefreshComfyFields</c>), igual que el replay de los efectos de foto — un evento
/// estático retendría cada vista vieja que tira un Rebuild.
/// </summary>
public static class ComfyFieldPicks
{
    private static IReadOnlyList<ComfyFieldKey> _current = [];

    public static IReadOnlyList<ComfyFieldKey> Current => _current;

    public static event EventHandler? Changed;

    public static bool IsPicked(ComfyFieldKey key) => _current.Contains(key);

    /// <summary>Reemplaza la lista (abrir un archivo, "Nuevo"). Avisa solo si cambió.</summary>
    public static void Set(IEnumerable<ComfyFieldKey>? keys)
    {
        var next = ComfyFields.Normalize(keys);
        if (next.SequenceEqual(_current)) return;
        _current = next;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Fija (al final de la lista) o suelta un campo.</summary>
    public static void Toggle(ComfyFieldKey key, bool picked)
    {
        if (picked == IsPicked(key)) return;
        Set(picked ? [.. _current, key] : _current.Where(k => k != key));
    }
}
