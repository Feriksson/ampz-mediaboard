using System.Text.Json;
using AmpzMediaBoard.Media.Comfy;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmpzMediaBoard.Controls.Comfy;

/// <summary>Un grafo del explorador (Workflow o Prompt): su árbol, o por qué no está.</summary>
public sealed class JsonGraphTab
{
    public JsonGraphTab(string name, string? json, bool promptGraph)
    {
        Name = name;
        Json = json;
        IsPrompt = promptGraph;
        if (json is null) return;

        try
        {
            Root = JsonTreeNode.Parse(json, promptGraph);
            // El objeto raíz no merece una fila: sus miembros son el primer nivel.
            Roots = Root.IsContainer ? Root.Children : [Root];
        }
        catch (JsonException)
        {
            Root = null;
        }
    }

    public string Name { get; }

    public bool IsPrompt { get; }

    /// <summary>El JSON tal como venía en el archivo, o null si el archivo no trae este grafo.</summary>
    public string? Json { get; }

    public JsonTreeNode? Root { get; }

    public IReadOnlyList<JsonTreeNode> Roots { get; } = [];

    public bool IsAvailable => Root is not null;

    /// <summary>El rótulo de la pestaña: dice por qué está apagada (una pestaña deshabilitada no muestra tooltip).</summary>
    public string Header => IsAvailable ? Name : $"{Name} (no está en este archivo)";
}

/// <summary>
/// El explorador de metadata de ComfyUI de UNA media: el Workflow (grafo del editor) y el Prompt (grafo de
/// la API) como árboles, búsqueda en claves y valores con siguiente/anterior, el valor seleccionado entero
/// con su ruta, copiar valor / copiar JSON, y el FIJADO de campos (checkbox en los inputs literales del
/// Prompt → <see cref="ComfyFieldPicks"/>). Hilo de UI. Portado de ampz-mediatagger sin "guardar en ComfyUI".
///
/// ⚠ Se cuelga del evento estático <see cref="ComfyFieldPicks.Changed"/> (otro explorador, o el mismo campo
/// en otro nodo de este árbol): quien lo crea TIENE que llamar <see cref="Detach"/> al cerrar.
/// </summary>
public sealed partial class ComfyInspectorViewModel : ObservableObject
{
    private readonly Func<string, bool> _setClipboard;
    private JsonTreeSearch _search = JsonTreeSearch.Empty;

    /// <param name="setClipboard">Copia el texto; false si el portapapeles estaba ocupado.</param>
    public ComfyInspectorViewModel(string filePath, ComfyMetadata metadata, Func<string, bool> setClipboard)
    {
        FilePath = filePath;
        _setClipboard = setClipboard;
        WorkflowTab = new JsonGraphTab("Workflow", metadata.Workflow, promptGraph: false);
        PromptTab = new JsonGraphTab("Prompt", metadata.Prompt, promptGraph: true);
        Tabs = [WorkflowTab, PromptTab];
        // El Prompt primero si está: es donde se fija, que es para lo que se abre casi siempre.
        _selectedTab = PromptTab.IsAvailable || !WorkflowTab.IsAvailable ? PromptTab : WorkflowTab;

        foreach (var tab in Tabs) tab.Root?.OnPickRequested(OnPickRequested);
        ComfyFieldPicks.Changed += OnPicksChanged;
    }

    public string FilePath { get; }

    public string FileName => Path.GetFileName(FilePath);

    public string Title => $"ComfyUI — {FileName}";

    public JsonGraphTab WorkflowTab { get; }

    public JsonGraphTab PromptTab { get; }

    public IReadOnlyList<JsonGraphTab> Tabs { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickHint))]
    [NotifyCanExecuteChangedFor(nameof(CopyJsonCommand), nameof(ExpandAllCommand), nameof(CollapseAllCommand))]
    private JsonGraphTab _selectedTab;

    /// <summary>
    /// Qué se puede fijar en la pestaña actual. ⚠ El Workflow es de SOLO LECTURA: sus widgets_values son
    /// posicionales y sin nombre, así que no hay identidad (clase › input) que fijar. Mapearlos por los
    /// <c>inputs[].widget.name</c> del editor no es confiable (widgets sin input, convertidos, de nodos
    /// custom): se descartó a propósito.
    /// </summary>
    public string PickHint => SelectedTab.IsPrompt
        ? "Tildá un input para verlo arriba de cada media (se identifica por clase › input, no por el id del nodo)."
        : PromptTab.IsAvailable
            ? "El Workflow es solo para mirar: para fijar campos, usá la pestaña Prompt."
            : "Este archivo trae solo el Workflow: fijar campos necesita el grafo Prompt (API), que no está.";

    /// <summary>El texto de búsqueda; se busca en vivo.</summary>
    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>"N coincidencias" / "2 de N" / "Sin coincidencias"; vacío sin búsqueda.</summary>
    [ObservableProperty]
    private string _matchSummary = string.Empty;

    public bool HasMatches => _search.Matches.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedValue), nameof(SelectedPath), nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(CopyValueCommand))]
    private JsonTreeNode? _selectedNode;

    public bool HasSelection => SelectedNode is not null;

    /// <summary>El valor seleccionado entero (el texto de un string, o el subárbol como JSON indentado).</summary>
    public string SelectedValue => SelectedNode?.RawValue ?? string.Empty;

    public string SelectedPath => SelectedNode is { } n
        ? n.PickKey is { } key ? $"{n.PathText}   ({key})" : n.PathText
        : "Elegí un nodo para ver su valor.";

    /// <summary>Resultado de la última acción (copiar, fijar).</summary>
    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>La vista trae el nodo a la vista (expandiendo sus ancestros) y lo selecciona.</summary>
    public event EventHandler<JsonTreeNode>? RevealRequested;

    partial void OnSearchTextChanged(string value) => RunSearch();

    partial void OnSelectedTabChanged(JsonGraphTab value)
    {
        SelectedNode = null;
        RunSearch();
    }

    private void RunSearch()
    {
        foreach (var node in _search.Matches) node.IsMatch = false;

        _search = SelectedTab.IsAvailable ? JsonTreeSearch.Run(SelectedTab.Roots, SearchText) : JsonTreeSearch.Empty;
        foreach (var node in _search.Matches) node.IsMatch = true;

        MatchSummary = _search.Summary;
        OnPropertyChanged(nameof(HasMatches));
        NextMatchCommand.NotifyCanExecuteChanged();
        PreviousMatchCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasMatches))]
    private void NextMatch() => Reveal(_search.Next());

    [RelayCommand(CanExecute = nameof(HasMatches))]
    private void PreviousMatch() => Reveal(_search.Previous());

    private void Reveal(JsonTreeNode? node)
    {
        MatchSummary = _search.Summary;
        if (node is null) return;

        foreach (var ancestor in node.Ancestors()) ancestor.IsExpanded = true;
        SelectedNode = node;
        RevealRequested?.Invoke(this, node);
    }

    /// <summary>Esc: limpia la búsqueda; false si ya estaba vacía (entonces la ventana se cierra).</summary>
    public bool ClearSearch()
    {
        if (SearchText.Length == 0) return false;
        SearchText = string.Empty;
        return true;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyValue()
    {
        if (SelectedNode is { } node)
            StatusMessage = _setClipboard(node.RawValue) ? $"Copiado el valor de {node.PathText}." : ClipboardBusy;
    }

    private bool CanUseTab() => SelectedTab.IsAvailable;

    [RelayCommand(CanExecute = nameof(CanUseTab))]
    private void CopyJson()
    {
        if (SelectedTab.Json is { } json)
            StatusMessage = _setClipboard(json) ? $"Copiado el JSON del {SelectedTab.Name}." : ClipboardBusy;
    }

    [RelayCommand(CanExecute = nameof(CanUseTab))]
    private void ExpandAll()
    {
        foreach (var node in SelectedTab.Roots.SelectMany(root => root.DescendantsAndSelf()))
        {
            if (node.IsContainer) node.IsExpanded = true;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseTab))]
    private void CollapseAll()
    {
        // Solo los nodos ya construidos pueden estar expandidos: los demás no se construyen para esto.
        foreach (var node in SelectedTab.Roots.SelectMany(root => root.BuiltDescendantsAndSelf())) node.IsExpanded = false;
    }

    /// <summary>Un checkbox del árbol: fija o suelta el campo en la lista del DOCUMENTO.</summary>
    private void OnPickRequested(JsonTreeNode node, bool picked)
    {
        if (node.PickKey is not { } key) return;
        ComfyFieldPicks.Toggle(key, picked);
        StatusMessage = picked ? $"Fijado: {key}. Se ve arriba de cada media que lo tenga." : $"Soltado: {key}.";
    }

    /// <summary>
    /// La lista cambió (este árbol, otro explorador, abrir otro archivo): los checkboxes construidos se
    /// ponen al día. Así tildar <c>steps</c> en un KSampler tilda también el de los otros KSampler.
    /// </summary>
    private void OnPicksChanged(object? sender, EventArgs e)
    {
        foreach (var tab in Tabs)
        {
            if (tab.Root is null) continue;
            foreach (var node in tab.Root.BuiltDescendantsAndSelf())
                if (node.PickKey is { } key) node.SyncPicked(ComfyFieldPicks.IsPicked(key));
        }
    }

    /// <summary>Se descuelga del evento estático. Lo llama la ventana en su Closed.</summary>
    public void Detach() => ComfyFieldPicks.Changed -= OnPicksChanged;

    private const string ClipboardBusy = "El portapapeles está ocupado por otra aplicación. Probá de nuevo.";
}
