using System.Text;
using System.Text.Json;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Parseo del JSON que escribe ComfyUI, tolerante a <c>NaN</c> / <c>Infinity</c>.
///
/// ⚠ ComfyUI serializa con el json de Python, que escribe <c>NaN</c>, <c>Infinity</c> y <c>-Infinity</c>
/// PELADOS cuando un widget float queda así (pasa de vez en cuando). <see cref="JsonDocument"/> los
/// rechaza y mediatagger, por eso, descartaba el grafo ENTERO en silencio: el archivo "no tenía
/// metadata". Acá, si el parseo estricto falla, se reintenta con esos tokens (fuera de strings)
/// reemplazados por <c>null</c>. Se pierde ese valor, no el grafo.
/// </summary>
public static class ComfyJson
{
    /// <summary>
    /// El texto con los <c>NaN</c>/<c>Infinity</c>/<c>-Infinity</c> que están FUERA de strings cambiados
    /// por <c>null</c>. Devuelve la MISMA instancia si no había ninguno (camino normal: sin copia).
    /// </summary>
    public static string Sanitize(string text)
    {
        StringBuilder? sb = null;
        var inString = false;
        var copiedUpTo = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\') i++;              // el escapado nunca cierra el string
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }

            // Solo al EMPEZAR un token (lo anterior no es parte de un identificador o número).
            if (i > 0 && IsWordChar(text[i - 1])) continue;
            var length = Match(text, i, "-Infinity") ?? Match(text, i, "Infinity") ?? Match(text, i, "NaN");
            if (length is not { } n) continue;

            sb ??= new StringBuilder(text.Length);
            sb.Append(text, copiedUpTo, i - copiedUpTo).Append("null");
            i += n - 1;
            copiedUpTo = i + 1;
        }

        return sb is null ? text : sb.Append(text, copiedUpTo, text.Length - copiedUpTo).ToString();
    }

    private static int? Match(string text, int at, string token)
    {
        if (string.CompareOrdinal(text, at, token, 0, token.Length) != 0) return null;
        var end = at + token.Length;
        return end < text.Length && IsWordChar(text[end]) ? null : token.Length;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '-' or '+';

    /// <summary>
    /// Parsea, con la red de <see cref="Sanitize"/>. <paramref name="usedText"/> es el texto que de verdad
    /// parseó (el original o el saneado). null si no es JSON ni así.
    /// </summary>
    public static JsonDocument? TryParse(string text, out string usedText)
    {
        usedText = text;
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
        }

        var sanitized = Sanitize(text);
        if (ReferenceEquals(sanitized, text)) return null;
        try
        {
            usedText = sanitized;
            return JsonDocument.Parse(sanitized);
        }
        catch (JsonException)
        {
            usedText = text;
            return null;
        }
    }

    /// <summary>
    /// El grafo que trae un valor: él mismo si es un objeto/array JSON, o el JSON que guarda si es un
    /// STRING JSON (algunos escritores lo codifican dos veces). null si no es un grafo (un escalar,
    /// basura). El texto devuelto es el que parsea (saneado si hizo falta).
    /// </summary>
    public static string? Graph(string text)
    {
        using var document = TryParse(text, out var used);
        if (document is null) return null;
        var root = document.RootElement;
        if (root.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return used;
        if (root.ValueKind == JsonValueKind.String && root.GetString() is { } inner)
        {
            using var innerDoc = TryParse(inner, out var innerUsed);
            if (innerDoc?.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return innerUsed;
        }
        return null;
    }
}
