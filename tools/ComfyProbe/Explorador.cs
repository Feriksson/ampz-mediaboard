using AmpzMediaBoard.Controls.Comfy;
using AmpzMediaBoard.Media.Comfy;

// Pruebas del EXPLORADOR (modelo, sin ventana): arbol perezoso, rotulos de nodos de ComfyUI, busqueda
// siguiente/anterior, rutas, y el FIJADO de campos por (class_type, input). Portadas en parte de
// WorkflowInspectorTests de ampz-mediatagger.

internal static partial class Program
{
    static partial void CasosPosteriores()
    {
        Explorador();
        CamposFijadosPosteriores();
    }

    /// <summary>Lo implementa la tarea de la tira de campos fijados (T4).</summary>
    static partial void CamposFijadosPosteriores();

    private const string PromptDosSamplers = """
        {"3":{"class_type":"KSampler","_meta":{"title":"Primer pase"},"inputs":{"seed":42,"steps":20,"sampler_name":"euler","model":["4",0]}},
         "10":{"class_type":"KSampler","inputs":{"seed":["11",0],"steps":8,"sampler_name":"dpmpp_2m"}},
         "11":{"class_type":"PrimitiveInt","inputs":{"value":777}},
         "6":{"class_type":"CLIPTextEncode","inputs":{"text":"a café\nat night","clip":["4",1]}}}
        """;

    private static void Explorador()
    {
        Console.WriteLine();
        Console.WriteLine("=== 8. EXPLORADOR: ARBOL PEREZOSO, ROTULOS, BUSQUEDA, RUTAS ===");

        var root = JsonTreeNode.Parse(Workflow);
        Check("hijos perezosos: nada construido hasta pedirlos", root.BuiltChildren.Count == 0 && root.Children.Count == 4);
        var nodes = root.Children.First(c => c.Name == "nodes");
        var primero = nodes.Children[0];
        Check("rotulo de un nodo del Workflow: tipo + id", primero.Caption == "KSampler (id 3)");
        var widget = primero.Children.First(c => c.Name == "widgets_values").Children[1];
        Check("ruta del nodo", widget.PathText == "nodes[0].widgets_values[1]" && widget.Summary == "\"fixed\"");
        Check("el Workflow NO tiene campos fijables", root.DescendantsAndSelf().All(n => !n.IsPickable));

        var prompt = JsonTreeNode.Parse(PromptDosSamplers, promptGraph: true);
        var n3 = prompt.Children.First(c => c.Name == "3");
        Check("rotulo de un nodo del Prompt: clase — titulo", n3.Caption == "KSampler — Primer pase");
        Check("resumen de contenedores", n3.Summary == "3 claves" && n3.Children.First(c => c.Name == "inputs").Summary == "4 claves");

        var search = JsonTreeSearch.Run(prompt.Children, "SAMPLER");
        // "sampler_name" (x2 nombres) + "KSampler" (x2 valores de class_type).
        Check("busca nombres y valores sin importar mayusculas", search.Matches.Count == 4 && search.Summary == "4 coincidencias");
        var a = search.Next();
        var b = search.Next();
        Check("siguiente en orden de documento", a is not null && b is not null && a != b && search.Summary == "2 de 4");
        search.Previous();
        Check("anterior vuelve", search.Current == a);
        search.Previous();
        Check("antes de la primera, la ultima", search.Current == search.Matches[^1]);
        Check("consulta en blanco: nada", JsonTreeSearch.Run(prompt.Children, "  ").Matches.Count == 0 && JsonTreeSearch.Empty.Summary == "");
        Check("sin coincidencias", JsonTreeSearch.Run(prompt.Children, "zzz").Summary == "Sin coincidencias");

        Console.WriteLine();
        Console.WriteLine("=== 9. FIJAR CAMPOS: IDENTIDAD (class_type, input), SOLO LITERALES DEL PROMPT ===");

        var inputs3 = n3.Children.First(c => c.Name == "inputs");
        var steps3 = inputs3.Children.First(c => c.Name == "steps");
        var model3 = inputs3.Children.First(c => c.Name == "model");
        Check("un input literal se fija como KSampler › steps", steps3.PickKey == new ComfyFieldKey("KSampler", "steps"));
        Check("un LINK no se fija", !model3.IsPickable);
        Check("class_type, _meta y los propios nodos no se fijan",
            !n3.IsPickable && !n3.Children.First(c => c.Name == "class_type").IsPickable && !inputs3.IsPickable);

        // Un "inputs" anidado mas abajo NO es un input de nodo.
        var raro = JsonTreeNode.Parse("""{"1":{"class_type":"X","inputs":{"cfg":{"inputs":{"a":1}}}}}""", promptGraph: true);
        var anidado = raro.Children[0].Children.First(c => c.Name == "inputs").Children[0].Children[0].Children[0];
        Check("un \"inputs\" anidado no cuenta", anidado.Name == "a" && !anidado.IsPickable);

        ComfyFieldPicks.Set([]);
        var copiado = "";
        var vm = new ComfyInspectorViewModel(@"D:\renders\x.png", new ComfyMetadata(Workflow, PromptDosSamplers), t => { copiado = t; return true; });
        Check("abre en el Prompt (es donde se fija)", vm.SelectedTab == vm.PromptTab && vm.PickHint.StartsWith("Tildá"));
        var steps10 = vm.PromptTab.Roots.First(c => c.Name == "10").Children.First(c => c.Name == "inputs").Children.First(c => c.Name == "steps");
        var steps3b = vm.PromptTab.Roots.First(c => c.Name == "3").Children.First(c => c.Name == "inputs").Children.First(c => c.Name == "steps");
        var cambios = 0;
        EventHandler contar = (_, _) => cambios++;
        ComfyFieldPicks.Changed += contar;
        steps10.IsPicked = true;   // lo que hace el checkbox (TwoWay)
        Check("tildar fija el campo en la lista del documento", ComfyFieldPicks.Current.SequenceEqual([new ComfyFieldKey("KSampler", "steps")]) && cambios == 1);
        Check("el MISMO campo en el otro KSampler se tilda solo", steps3b.IsPicked);
        steps3b.IsPicked = false;
        Check("destildar cualquiera lo suelta (y el otro se destilda)", ComfyFieldPicks.Current.Count == 0 && !steps10.IsPicked);

        ComfyFieldPicks.Set([new ComfyFieldKey("KSampler", "sampler_name")]);
        var nuevo = new ComfyInspectorViewModel(@"D:\renders\y.png", new ComfyMetadata(null, PromptDosSamplers), _ => true);
        var sampler = nuevo.PromptTab.Roots.First(c => c.Name == "3").Children.First(c => c.Name == "inputs").Children.First(c => c.Name == "sampler_name");
        Check("un explorador nuevo arranca con lo ya fijado tildado", sampler.IsPicked);
        Check("solo Prompt: la pestaña Workflow dice por que esta apagada", !nuevo.WorkflowTab.IsAvailable && nuevo.WorkflowTab.Header.Contains("no está"));

        var soloWorkflow = new ComfyInspectorViewModel(@"D:\renders\z.png", new ComfyMetadata(Workflow, null), _ => true);
        Check("solo Workflow: abre ahi y explica que fijar necesita el Prompt",
            soloWorkflow.SelectedTab == soloWorkflow.WorkflowTab && soloWorkflow.PickHint.Contains("necesita el grafo Prompt"));

        vm.SelectedNode = steps10;
        vm.CopyValueCommand.Execute(null);
        Check("copiar valor copia el valor y lo dice", copiado == "8" && vm.StatusMessage!.StartsWith("Copiado"));
        Check("la ruta del detalle incluye la identidad del campo", vm.SelectedPath == "10.inputs.steps   (KSampler › steps)");
        vm.CopyJsonCommand.Execute(null);
        Check("copiar JSON copia el grafo tal cual", copiado == PromptDosSamplers);

        vm.SearchText = "dpmpp";
        vm.NextMatchCommand.Execute(null);
        Check("buscar y siguiente selecciona y expande el camino",
            vm.SelectedNode?.Name == "sampler_name" && vm.SelectedNode.Parent!.IsExpanded && vm.SelectedNode.IsMatch);
        Check("Esc limpia la busqueda primero", vm.ClearSearch() && !vm.ClearSearch());

        ComfyFieldPicks.Set([new ComfyFieldKey("KSampler", "steps")]);
        Check("abierto: un cambio de la lista le llega", steps10.IsPicked);
        foreach (var v in new[] { vm, nuevo, soloWorkflow }) v.Detach();
        cambios = 0;
        ComfyFieldPicks.Set([new ComfyFieldKey("X", "y")]);
        Check("Detach: los exploradores cerrados ya no escuchan (no se retienen)", steps10.IsPicked && cambios == 1);
        ComfyFieldPicks.Changed -= contar;
        ComfyFieldPicks.Set([]);

        // La ventana se CONSTRUYE (parsea su XAML) sin mostrarse: atrapa un XAML roto sin tocar el escritorio.
        try
        {
            var w = (System.Windows.Window)Activator.CreateInstance(typeof(ComfyInspectorWindow),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
                [new ComfyInspectorViewModel(@"D:\renders\w.png", new ComfyMetadata(Workflow, PromptDosSamplers), _ => true)], null)!;
            // Los bindings se resuelven con prioridad DataBind: se vacía la cola del Dispatcher.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Check("la ventana del explorador se construye (XAML valido) sin mostrarse", w.Title == "ComfyUI — w.png" && !w.IsVisible);
            w.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"      {ex.GetBaseException().Message}");
            Check("la ventana del explorador se construye (XAML valido) sin mostrarse", false);
        }

        var conNaN = JsonTreeNode.Parse("""{"3":{"class_type":"KSampler","inputs":{"cfg":NaN}}}""", promptGraph: true);
        Check("el arbol tambien abre un Prompt con NaN", conNaN.Children[0].Children.First(c => c.Name == "inputs").Children[0].Summary == "null");
    }
}
