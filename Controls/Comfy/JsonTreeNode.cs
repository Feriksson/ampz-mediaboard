using System.Text.Encodings.Web;
using System.Text.Json;
using AmpzMediaBoard.Media.Comfy;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmpzMediaBoard.Controls.Comfy;

/// <summary>
/// Un nodo de un documento JSON mostrado como árbol: un miembro de objeto, un elemento de array o la
/// raíz. Los hijos se construyen al primer uso (una rama colapsada no cuesta nada: un workflow trae
/// miles de nodos). Los nodos de grafos de ComfyUI llevan un rótulo que dice qué son: nodo del Prompt
/// (<c>"3" · KSampler</c>) o del Workflow (<c>[2] · CLIPTextEncode (id 6)</c>).
///
/// En el grafo PROMPT, cada input literal de un nodo (<c>"3".inputs.steps</c>) trae su
/// <see cref="PickKey"/> (class_type + input): es lo que el checkbox fija. Los links no se fijan (su valor
/// vive en otro nodo) y el Workflow nunca (sus widgets son posicionales, sin nombre).
///
/// Portado de ampz-mediatagger (App/Comfy/JsonTreeNode), con el fijado de campos agregado.
/// </summary>
public sealed partial class JsonTreeNode : ObservableObject
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly JsonElement _element;
    private readonly bool _promptGraph;
    private IReadOnlyList<JsonTreeNode>? _children;

    /// <summary>Lo llama el nodo cuando el usuario tilda/destilda su checkbox (lo cuelga el ViewModel en la raíz).</summary>
    private Action<JsonTreeNode, bool>? _pickRequested;

    /// <summary>true mientras el ViewModel sincroniza IsPicked desde la lista: no es un clic del usuario.</summary>
    private bool _syncing;

    private JsonTreeNode(JsonElement element, JsonTreeNode? parent, string? name, int? index, bool promptGraph)
    {
        _element = element;
        _promptGraph = promptGraph;
        Parent = parent;
        Name = name;
        Index = index;
        Depth = parent is null ? 0 : parent.Depth + 1;
        Caption = CaptionOf(element, isArrayElement: index is not null);
        PickKey = PickKeyOf();
        if (PickKey is { } key) _isPicked = ComfyFieldPicks.IsPicked(key);
    }

    /// <summary>Parsea un documento (tolera NaN, ver ComfyJson); la raíz devuelta es dueña de una copia de los datos.</summary>
    /// <exception cref="JsonException">El texto no es JSON.</exception>
    public static JsonTreeNode Parse(string json, bool promptGraph = false)
    {
        using var document = ComfyJson.TryParse(json, out _) ?? throw new JsonException("No es JSON.");
        return new JsonTreeNode(document.RootElement.Clone(), null, null, null, promptGraph);
    }

    public JsonTreeNode? Parent { get; }

    /// <summary>El nombre del miembro (en objetos), o null.</summary>
    public string? Name { get; }

    /// <summary>La posición en el array padre (en arrays), o null.</summary>
    public int? Index { get; }

    public int Depth { get; }

    public JsonValueKind Kind => _element.ValueKind;

    public bool IsContainer => Kind is JsonValueKind.Object or JsonValueKind.Array;

    /// <summary>La clave como se muestra: el nombre, "[índice]" o "(raíz)".</summary>
    public string KeyText => Name ?? (Index is { } index ? $"[{index}]" : "(raíz)");

    /// <summary>Qué nodo de ComfyUI es (su clase o tipo), o null para el resto.</summary>
    public string? Caption { get; }

    /// <summary>Identidad del campo para fijarlo (solo inputs literales del grafo Prompt), o null.</summary>
    public ComfyFieldKey? PickKey { get; }

    public bool IsPickable => PickKey is not null;

    /// <summary>El campo está fijado (checkbox). TwoWay desde la vista: el cambio del usuario pasa a la lista.</summary>
    [ObservableProperty]
    private bool _isPicked;

    partial void OnIsPickedChanged(bool value)
    {
        if (_syncing || PickKey is null) return;
        Root._pickRequested?.Invoke(this, value);
    }

    /// <summary>Pone IsPicked SIN avisar como si fuera un clic (la lista cambió por otro lado).</summary>
    internal void SyncPicked(bool value)
    {
        _syncing = true;
        try { IsPicked = value; }
        finally { _syncing = false; }
    }

    internal void OnPickRequested(Action<JsonTreeNode, bool> handler) => _pickRequested = handler;

    public JsonTreeNode Root
    {
        get
        {
            var node = this;
            while (node.Parent is not null) node = node.Parent;
            return node;
        }
    }

    public int ChildCount => Kind switch
    {
        JsonValueKind.Object => _element.EnumerateObject().Count(),
        JsonValueKind.Array => _element.GetArrayLength(),
        _ => 0,
    };

    /// <summary>"5 claves" / "3 ítems" en contenedores; el valor en primitivos.</summary>
    public string Summary => Kind switch
    {
        JsonValueKind.Object => ChildCount == 1 ? "1 clave" : $"{ChildCount:N0} claves",
        JsonValueKind.Array => ChildCount == 1 ? "1 ítem" : $"{ChildCount:N0} ítems",
        JsonValueKind.String => $"\"{SingleLine(RawValue)}\"",
        _ => RawValue,
    };

    /// <summary>
    /// El valor como texto: el contenido de un string (sin escapes), un número o literal tal cual; en un
    /// contenedor, el subárbol como JSON indentado (lo que copia "Copiar valor" y muestra el detalle).
    /// </summary>
    public string RawValue => Kind switch
    {
        JsonValueKind.String => _element.GetString() ?? string.Empty,
        JsonValueKind.Object or JsonValueKind.Array => JsonSerializer.Serialize(_element, PrettyOptions),
        _ => _element.GetRawText(),
    };

    /// <summary>El valor primitivo que busca <see cref="JsonTreeSearch"/>; null en contenedores.</summary>
    public string? SearchableValue => IsContainer ? null : RawValue;

    /// <summary>La ruta del nodo, p. ej. <c>nodes[2].widgets_values[0]</c>.</summary>
    public string PathText
    {
        get
        {
            if (Parent is null) return "(raíz)";

            var nodes = new List<JsonTreeNode> { this };
            nodes.AddRange(Ancestors().Where(node => node.Parent is not null));
            nodes.Reverse();
            var path = new System.Text.StringBuilder();
            foreach (var node in nodes)
            {
                if (node.Name is { } name) path.Append(path.Length == 0 ? name : "." + name);
                else path.Append('[').Append(node.Index).Append(']');
            }
            return path.ToString();
        }
    }

    public IReadOnlyList<JsonTreeNode> Children => _children ??= BuildChildren();

    /// <summary>Los hijos construidos hasta ahora (ninguno hasta que se leyó <see cref="Children"/>).</summary>
    public IReadOnlyList<JsonTreeNode> BuiltChildren => _children ?? [];

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>El nodo coincide con la búsqueda actual.</summary>
    [ObservableProperty]
    private bool _isMatch;

    /// <summary>Los ancestros, del padre a la raíz.</summary>
    public IEnumerable<JsonTreeNode> Ancestors()
    {
        for (var node = Parent; node is not null; node = node.Parent) yield return node;
    }

    /// <summary>El nodo y todos sus descendientes en orden de documento (construye cada rama).</summary>
    public IEnumerable<JsonTreeNode> DescendantsAndSelf()
    {
        var stack = new Stack<JsonTreeNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            for (var i = node.Children.Count - 1; i >= 0; i--) stack.Push(node.Children[i]);
        }
    }

    /// <summary>Los nodos YA construidos (no construye ramas nuevas): para sincronizar checkboxes barato.</summary>
    public IEnumerable<JsonTreeNode> BuiltDescendantsAndSelf()
    {
        var stack = new Stack<JsonTreeNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            foreach (var child in node.BuiltChildren) stack.Push(child);
        }
    }

    private IReadOnlyList<JsonTreeNode> BuildChildren() => Kind switch
    {
        JsonValueKind.Object => [.. _element.EnumerateObject().Select(member => new JsonTreeNode(member.Value, this, member.Name, null, _promptGraph))],
        JsonValueKind.Array => [.. _element.EnumerateArray().Select((item, i) => new JsonTreeNode(item, this, null, i, _promptGraph))],
        _ => [],
    };

    // Prompt: raíz { "<id>": { "class_type": "KSampler", "inputs": { "<input>": literal | link } } }. Solo
    // exactamente a esa profundidad (raíz → nodo → inputs → input): un "inputs" anidado en otro lado no es
    // un input de nodo.
    private ComfyFieldKey? PickKeyOf()
    {
        if (!_promptGraph || Name is null || Parent is not { Name: "inputs" } inputs ||
            inputs.Parent is not { } node || node.Parent is not { Parent: null } ||
            ComfyFields.ClassType(node._element) is not { } classType || !ComfyFields.IsPickable(_element))
            return null;
        return new ComfyFieldKey(classType, Name);
    }

    // Prompt (API): { "3": { "class_type": "KSampler", "_meta": { "title": "…" } } }.
    // Workflow (editor): { "nodes": [ { "id": 6, "type": "CLIPTextEncode", "title": "…" } ] } (también en subgrafos).
    private static string? CaptionOf(JsonElement element, bool isArrayElement)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        if (!isArrayElement && StringMember(element, "class_type") is { } classType)
        {
            var title = element.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
                ? StringMember(meta, "title")
                : null;
            return WithTitle(classType, title);
        }

        if (isArrayElement && StringMember(element, "type") is { } type)
        {
            var id = element.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.GetRawText()
                : null;
            var caption = WithTitle(type, StringMember(element, "title"));
            return id is null ? caption : $"{caption} (id {id})";
        }

        return null;
    }

    private static string WithTitle(string type, string? title) =>
        string.IsNullOrWhiteSpace(title) || string.Equals(title, type, StringComparison.Ordinal) ? type : $"{type} — {title}";

    private static string? StringMember(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string SingleLine(string text)
    {
        const int Max = 200;
        var line = text.ReplaceLineEndings(" ⏎ ");
        return line.Length > Max ? line[..Max] + "…" : line;
    }
}
