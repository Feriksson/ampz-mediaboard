using System.IO;
using System.Text.Json;
using AmpzMediaBoard.Media.Comfy;

// Pruebas de la RESOLUCION de los campos fijados sobre un grafo Prompt: valores por clase › input, varios
// nodos, etiquetas ambiguas, links seguidos (primitivos / seeds) y lo que se muestra si no se puede.

internal static partial class Program
{
    static partial void CamposFijadosPosteriores()
    {
        Console.WriteLine();
        Console.WriteLine("=== 10. CAMPOS FIJADOS: VALORES, VARIOS NODOS, ETIQUETAS, LINKS ===");

        var steps = new ComfyFieldKey("KSampler", "steps");
        var sampler = new ComfyFieldKey("KSampler", "sampler_name");
        var seed = new ComfyFieldKey("KSampler", "seed");
        var text = new ComfyFieldKey("CLIPTextEncode", "text");

        var r = ComfyFields.Resolve(PromptDosSamplers, [steps]);
        Check("dos KSampler: los dos valores, ordenados por id numerico (3 antes que 10)", r.Single().Text == "steps: 20 / 8");

        r = ComfyFields.Resolve(PromptDosSamplers, [sampler, text]);
        Check("en el orden de la lista", r.Select(f => f.Key).SequenceEqual([sampler, text]));
        Check("un string va compacto, en una linea", r[1].Text == "text: a café at night");

        r = ComfyFields.Resolve(PromptDosSamplers, [seed]);
        Check("un link a un primitivo (un solo literal) se sigue", r.Single().Text == "seed: 42 / 777");

        var noEsta = ComfyFields.Resolve(PromptDosSamplers, [new ComfyFieldKey("VAEDecode", "samples"), new ComfyFieldKey("KSampler", "denoise")]);
        Check("un campo que la media no tiene NO se muestra", noEsta.Count == 0);
        Check("sin grafo o sin campos: nada", ComfyFields.Resolve(null, [steps]).Count == 0 && ComfyFields.Resolve(PromptDosSamplers, []).Count == 0);
        Check("grafo roto: nada, sin tirar", ComfyFields.Resolve("{roto", [steps]).Count == 0);

        var modelo = ComfyFields.Resolve(PromptDosSamplers, [new ComfyFieldKey("KSampler", "model")]);
        Check("un link a un nodo que no esta en el grafo: → nodo N", modelo.Single().Text == "model: → nodo 4");

        const string cadena = """
            {"1":{"class_type":"KSampler","inputs":{"seed":["2",0],"cfg":["3",0],"steps":["5",0]}},
             "2":{"class_type":"Reroute","inputs":{"x":["4",0]}},
             "4":{"class_type":"Seed (rgthree)","inputs":{"seed":123}},
             "3":{"class_type":"Mix","inputs":{"a":1.5,"b":2.5}},
             "5":{"class_type":"R1","inputs":{"x":["6",0]}},
             "6":{"class_type":"R2","inputs":{"x":["7",0]}},
             "7":{"class_type":"Int","inputs":{"value":30}}}
            """;
        r = ComfyFields.Resolve(cadena, [seed, new ComfyFieldKey("KSampler", "cfg"), steps]);
        Check("dos saltos (reroute → seed) llegan", r[0].Text == "seed: 123");
        Check("un nodo con varios literales es ambiguo: → nodo N", r[1].Text == "cfg: → nodo 3");
        Check("mas de dos saltos no se siguen: → nodo N", r[2].Text == "steps: → nodo 7");

        Check("etiqueta = el input a secas si no hay otro igual", ComfyFields.Label(steps, [steps, sampler]) == "steps");
        var otroSeed = new ComfyFieldKey("RandomNoise", "seed");
        Check("dos campos con el MISMO input: Nodo › input", ComfyFields.Label(seed, [seed, otroSeed]) == "KSampler › seed");

        Check("un link es [\"id\", slot] con id STRING; un array de dos literales no",
            ComfyFields.IsLink(Elem("""["4",0]""")) && !ComfyFields.IsLink(Elem("""[4,1]""")) &&
            !ComfyFields.IsLink(Elem("""[1.5,2]""")) && !ComfyFields.IsLink(Elem("""["a","b"]""")) && !ComfyFields.IsLink(Elem("""["4",0,1]""")));
        Check("formato: bools, null y numeros tal cual",
            ComfyFields.Format(Elem("true")) == "true" && ComfyFields.Format(Elem("null")) == "null" && ComfyFields.Format(Elem("7.50")) == "7.50");

        Check("normalizar: sin vacios ni repetidos, bordes recortados, en orden",
            ComfyFields.Normalize([steps, new(" KSampler ", "steps "), new("", "x"), sampler]).SequenceEqual([steps, sampler]));
        Check("un Prompt con NaN igual resuelve", ComfyFields.Resolve("""{"3":{"class_type":"KSampler","inputs":{"cfg":NaN,"steps":5}}}""", [steps]).Single().Text == "steps: 5");

        // La lista del documento: Set avisa solo si cambia; Toggle agrega al final y quita.
        ComfyFieldPicks.Set([]);
        var avisos = 0;
        EventHandler contar = (_, _) => avisos++;
        ComfyFieldPicks.Changed += contar;
        ComfyFieldPicks.Toggle(steps, true);
        ComfyFieldPicks.Toggle(sampler, true);
        ComfyFieldPicks.Toggle(steps, true);   // ya estaba: no avisa
        Check("Toggle agrega al final y no repite", ComfyFieldPicks.Current.SequenceEqual([steps, sampler]) && avisos == 2);
        ComfyFieldPicks.Set([steps, sampler]);
        Check("Set con la misma lista no avisa", avisos == 2);
        ComfyFieldPicks.Toggle(steps, false);
        Check("Toggle quita", ComfyFieldPicks.Current.SequenceEqual([sampler]) && avisos == 3);
        ComfyFieldPicks.Changed -= contar;
        ComfyFieldPicks.Set([]);

        // La vista de un sector se CONSTRUYE (parsea su XAML) sin mostrarse: la tira empieza colapsada y
        // aparece con una nota. Sin VLC: el sector es de un archivo AUSENTE.
        try
        {
            // Los recursos de App.xaml (estilos de la cabecera): se cargan SIN correr la app (no hay Run ni
            // OnStartup: nada de VLC ni ventanas).
            if (System.Windows.Application.Current is null) new AmpzMediaBoard.App().InitializeComponent();
            var node = new AmpzMediaBoard.Layout.SectorNode();
            node.MarkMissing(@"D:\renders\no-esta.mp4");
            var view = new AmpzMediaBoard.Controls.SectorView { DataContext = node };
            var strip = (System.Windows.FrameworkElement)view.FindName("InfoStrip");
            var colapsada = strip.Visibility == System.Windows.Visibility.Collapsed;
            node.SetNote("rs256 + gppfan");
            Check("SectorView se construye; la tira arranca colapsada y aparece con nota",
                colapsada && strip.Visibility == System.Windows.Visibility.Visible);
            node.SetNote(null);
            Check("y sin nota (ni campos) se vuelve a colapsar", strip.Visibility == System.Windows.Visibility.Collapsed);
            view.Detach();

            // De punta a punta, con una IMAGEN real (el PNG sintetico de 1x1 decodifica: sin VLC): la
            // metadata llega en segundo plano y vuelve al Dispatcher; fijar un campo arma la tira.
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var dir = Path.Combine(Path.GetTempPath(), "comfyprobe-vista-" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            var png = Path.Combine(dir, "render.png");
            File.WriteAllBytes(png, new PngBuilder().Text("prompt", PromptDosSamplers).ImageData().End().ToArray());
            var conMeta = new AmpzMediaBoard.Layout.SectorNode();
            var vista = new AmpzMediaBoard.Controls.SectorView { DataContext = conMeta };
            conMeta.Load(png);
            var limite = Environment.TickCount64 + 5000;
            while (conMeta.Comfy is null && Environment.TickCount64 < limite)
                dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            var tira = (System.Windows.FrameworkElement)vista.FindName("InfoStrip");
            var panel = (System.Windows.Controls.WrapPanel)vista.FindName("ComfyFieldsPanel");
            var boton = (System.Windows.FrameworkElement)vista.FindName("ComfyButton");
            Check("la metadata llega al nodo (fuera del hilo, de vuelta en el Dispatcher) y aparece el ⓘ",
                conMeta.Comfy?.Prompt == PromptDosSamplers && boton.Visibility == System.Windows.Visibility.Visible);
            Check("sin campos fijados la tira sigue colapsada", tira.Visibility == System.Windows.Visibility.Collapsed);

            ComfyFieldPicks.Set([new ComfyFieldKey("KSampler", "steps"), new ComfyFieldKey("CLIPTextEncode", "text"), new ComfyFieldKey("VAEDecode", "x")]);
            AmpzMediaBoard.Controls.SectorView.RefreshComfyFields(vista);   // lo que hace MainWindow al cambiar la lista
            var textos = panel.Children.OfType<System.Windows.Controls.TextBlock>()
                .Select(t => string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))).ToList();
            Check("fijar arma la tira con los campos que la media TIENE",
                tira.Visibility == System.Windows.Visibility.Visible && textos.SequenceEqual(["steps: 20 / 8", "text: a café at night"]));
            ComfyFieldPicks.Set([]);
            AmpzMediaBoard.Controls.SectorView.RefreshComfyFields(vista);
            Check("soltar todo la vuelve a colapsar", tira.Visibility == System.Windows.Visibility.Collapsed && panel.Children.Count == 0);
            conMeta.Unload();
            Check("vaciar el sector suelta la metadata", conMeta.Comfy is null && boton.Visibility == System.Windows.Visibility.Collapsed);
            vista.Detach();
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"      {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
            Check("SectorView se construye; la tira arranca colapsada y aparece con nota", false);
        }
    }

    private static JsonElement Elem(string json)
    {
        using var d = JsonDocument.Parse(json);
        return d.RootElement.Clone();
    }

    /// <summary>Archivo real: las clases del Prompt y los valores de algunos campos tipicos.</summary>
    static partial void ReleerPosterior(string path, ComfyMetadata? m)
    {
        if (m?.Prompt is not { } prompt) return;
        using var doc = ComfyJson.TryParse(prompt, out _);
        if (doc is null) { Console.WriteLine("  prompt ilegible"); return; }
        var clases = doc.RootElement.EnumerateObject().Select(n => ComfyFields.ClassType(n.Value) ?? "?").ToList();
        Console.WriteLine($"  nodos del prompt: {clases.Count} ({string.Join(", ", clases.Distinct().Take(12))})");

        // Cada input literal del primer nodo de cada clase, como lo veria la tira si se fijara.
        var keys = doc.RootElement.EnumerateObject()
            .Where(n => ComfyFields.ClassType(n.Value) is not null && n.Value.TryGetProperty("inputs", out var i) && i.ValueKind == JsonValueKind.Object)
            .SelectMany(n => n.Value.GetProperty("inputs").EnumerateObject().Take(3).Select(i => new ComfyFieldKey(ComfyFields.ClassType(n.Value)!, i.Name)))
            .Distinct().Take(10).ToList();
        foreach (var f in ComfyFields.Resolve(prompt, keys))
        {
            var t = f.Text.Length > 110 ? f.Text[..110] + "…" : f.Text;
            Console.WriteLine($"    {f.Key.Node} → {t}");
        }
    }
}
