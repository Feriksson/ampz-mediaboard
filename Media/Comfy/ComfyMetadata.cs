namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Los grafos de ComfyUI embebidos en una imagen o video generado, como TEXTO JSON (no re-serializado).
/// <see cref="Workflow"/> es el grafo del EDITOR (nodos, links, layout; los valores de los widgets son
/// posicionales, sin nombre); <see cref="Prompt"/> es el grafo de la API (id de nodo → class_type +
/// inputs CON NOMBRE): es el que sirve para fijar campos (ver ComfyFields).
///
/// Portado de ampz-mediatagger (MediaTagger.Core/Comfy), copiado a propósito: las dos apps no
/// comparten código. Sin el exportador a ComfyUI (no hace falta acá).
/// </summary>
public sealed record ComfyMetadata(string? Workflow, string? Prompt)
{
    public bool HasAny => Workflow is not null || Prompt is not null;
}
