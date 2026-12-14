using System.Text.Json;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Junta los grafos que encuentra un lector de formato: gana el PRIMER valor válido de cada clave (un
/// escritor puede agregar una copia vieja después). Un valor cuenta solo si es un objeto/array JSON, o
/// un string JSON que guarda uno (ver <see cref="ComfyJson.Graph"/>, que además tolera NaN).
/// </summary>
internal sealed class ComfyGraphCollector
{
    public string? Workflow { get; private set; }

    public string? Prompt { get; private set; }

    /// <summary>Ya están los dos: el lector puede cortar antes.</summary>
    public bool IsComplete => Workflow is not null && Prompt is not null;

    /// <summary>Un valor con nombre: <c>workflow</c> / <c>prompt</c> (cualquier caja), o un <c>comment</c> con los dos.</summary>
    public void OfferNamed(string name, string text)
    {
        if (name.Equals("comment", StringComparison.OrdinalIgnoreCase)) OfferComment(text);
        else Offer(name, text);
    }

    /// <summary>El valor de una clave <c>workflow</c> o <c>prompt</c> (cualquier caja); otras claves se ignoran.</summary>
    public void Offer(string key, string text)
    {
        var isWorkflow = key.Equals("workflow", StringComparison.OrdinalIgnoreCase);
        if (!isWorkflow && !key.Equals("prompt", StringComparison.OrdinalIgnoreCase)) return;
        if ((isWorkflow ? Workflow : Prompt) is not null || ComfyJson.Graph(text) is not { } graph) return;

        if (isWorkflow) Workflow = graph;
        else Prompt = graph;
    }

    /// <summary>
    /// Un comentario con un objeto JSON de miembros <c>workflow</c> y/o <c>prompt</c> (lo que escribe
    /// VideoHelperSuite); cada miembro puede ser el grafo o un string JSON que lo guarda.
    /// </summary>
    public void OfferComment(string text)
    {
        if (text.Length > ComfyStreams.MaxBlockLength) return;

        using var document = ComfyJson.TryParse(text, out _);
        if (document?.RootElement.ValueKind != JsonValueKind.Object) return;   // un comentario común

        foreach (var member in document.RootElement.EnumerateObject())
        {
            switch (member.Value.ValueKind)
            {
                case JsonValueKind.Object or JsonValueKind.Array:
                    Offer(member.Name, member.Value.GetRawText());
                    break;
                case JsonValueKind.String:
                    Offer(member.Name, member.Value.GetString()!);
                    break;
            }
        }
    }

    public ComfyMetadata? ToMetadata() => Workflow is null && Prompt is null ? null : new ComfyMetadata(Workflow, Prompt);
}
