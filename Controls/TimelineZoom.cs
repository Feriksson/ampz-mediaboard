namespace AmpzMediaBoard.Controls;

/// <summary>
/// Reglas PURAS del zoom del track (rueda sobre la <see cref="LoopTimeline"/>): qué tramo del clip
/// se ve, cómo se acerca alrededor del cursor, cómo se corre y cómo sigue al playhead.
///
/// El estado es (zoom, inicio de la ventana en ms) y vive en el <c>SectorNode</c> (runtime, nunca
/// persistido). La ventana se DERIVA siempre de ese par más la duración: así un clip que todavía
/// no sabe su duración (0) o que cambió de largo nunca deja una ventana fuera del clip — se
/// sanea al dibujar, no al guardar.
///
/// Sin WPF ni VLC a propósito: se prueba en <c>tools/BoardProbe</c> (caso 29).
/// </summary>
public static class TimelineZoom
{
    /// <summary>Techo del zoom: con 64× un clip de 10 min muestra ~9 s en el riel.</summary>
    public const double MaxZoom = 64;

    /// <summary>
    /// La ventana nunca baja de esto. Por debajo de ~200 ms el riel muestra 5 cuadros y los
    /// markers (separación mínima 120 ms) ya no caben: acercar más no da precisión, da ruido.
    /// </summary>
    public const double MinWindowMs = 200;

    /// <summary>Factor por muesca de la rueda (120 de delta). 1,25: ~10 muescas de 1× a 9×.</summary>
    public const double StepFactor = 1.25;

    /// <summary>Corrimiento con Shift+rueda: esta fracción de la ventana por muesca.</summary>
    public const double PanFraction = 0.15;

    /// <summary>Zoom máximo para ESTE clip: el menor entre 64× y el que deja la ventana en 200 ms.</summary>
    public static double MaxZoomFor(double durationMs) =>
        durationMs <= 0 ? 1 : Math.Clamp(durationMs / MinWindowMs, 1, MaxZoom);

    public static double ClampZoom(double zoom, double durationMs) =>
        double.IsFinite(zoom) ? Math.Clamp(zoom, 1, MaxZoomFor(durationMs)) : 1;

    /// <summary>
    /// Zoom tras <paramref name="wheelDelta"/> de rueda (positivo = acercar). Proporcional al
    /// delta y no "un paso por evento": las ruedas de alta resolución mandan deltas chicos.
    /// </summary>
    public static double Step(double zoom, int wheelDelta, double durationMs) =>
        ClampZoom(zoom * Math.Pow(StepFactor, wheelDelta / 120.0), durationMs);

    /// <summary>
    /// La ventana visible saneada: [inicio, fin] dentro de [0, duración], ancho = duración / zoom.
    /// Con duración 0 la ventana es [0, 0] (nada que ver todavía).
    /// </summary>
    public static (double StartMs, double EndMs) Window(double durationMs, double zoom, double startMs)
    {
        if (durationMs <= 0) return (0, 0);
        var span = durationMs / ClampZoom(zoom, durationMs);
        var start = ClampStart(startMs, span, durationMs);
        return (start, start + span);
    }

    private static double ClampStart(double startMs, double span, double durationMs) =>
        double.IsFinite(startMs) ? Math.Clamp(startMs, 0, Math.Max(0, durationMs - span)) : 0;

    /// <summary>
    /// Inicio de la ventana tras pasar a <paramref name="newZoom"/> dejando <paramref name="anchorMs"/>
    /// (el instante bajo el cursor) en el MISMO píxel. Es lo que hace sentir el zoom "alrededor del
    /// mouse": la fracción del ancho donde estaba el ancla se conserva.
    /// </summary>
    public static double ZoomAround(double durationMs, double zoom, double startMs, double newZoom, double anchorMs)
    {
        if (durationMs <= 0) return 0;
        var (start, end) = Window(durationMs, zoom, startMs);
        var fraction = end > start ? Math.Clamp((anchorMs - start) / (end - start), 0, 1) : 0.5;
        var newSpan = durationMs / ClampZoom(newZoom, durationMs);
        return ClampStart(anchorMs - fraction * newSpan, newSpan, durationMs);
    }

    /// <summary>Inicio tras correr la ventana <paramref name="deltaMs"/> (negativo = hacia el principio).</summary>
    public static double Pan(double durationMs, double zoom, double startMs, double deltaMs)
    {
        var (start, end) = Window(durationMs, zoom, startMs);
        return ClampStart(start + deltaMs, end - start, durationMs);
    }

    /// <summary>
    /// Seguimiento del playhead, estilo PÁGINA: si en esta vuelta el playhead SALIÓ de la ventana
    /// (estaba adentro y ahora no), la ventana salta para que vuelva a quedar a la vista — hacia
    /// adelante lo deja en el borde izquierdo (una página nueva), hacia atrás (vuelta del loop a A)
    /// también. Devuelve null si no hay que mover nada.
    ///
    /// ⚠ Solo cuando SALE, no "cuando está afuera": si el usuario corrió la ventana a mano lejos
    /// del playhead (Shift+rueda) mientras reproduce, seguir en cada tick le arrancaría la vista de
    /// la mano. Vuelve a seguir cuando el playhead entra de nuevo a la ventana.
    /// Con zoom 1 la ventana es el clip entero y nunca hay nada que seguir.
    /// </summary>
    public static double? Follow(double durationMs, double zoom, double startMs, double previousMs, double positionMs)
    {
        if (durationMs <= 0 || ClampZoom(zoom, durationMs) <= 1) return null;
        var (start, end) = Window(durationMs, zoom, startMs);
        var wasInside = previousMs >= start && previousMs <= end;
        var isInside = positionMs >= start && positionMs <= end;
        if (!wasInside || isInside) return null;
        return ClampStart(positionMs, end - start, durationMs);
    }

    /// <summary>ms → x dentro de la ventana. SIN recortar: lo que cae afuera queda fuera del ancho (lo tapa el clip del control).</summary>
    public static double MsToX(double ms, double startMs, double endMs, double width) =>
        endMs > startMs ? (ms - startMs) / (endMs - startMs) * width : 0;

    /// <summary>x → ms dentro de la ventana, recortado a la ventana (un click en el borde no sale del tramo visible).</summary>
    public static double XToMs(double x, double startMs, double endMs, double width) =>
        width > 0 && endMs > startMs ? startMs + Math.Clamp(x / width, 0, 1) * (endMs - startMs) : startMs;
}
