using System.Globalization;

namespace AmpzMediaBoard.Media;

/// <summary>
/// Reglas PURAS de la velocidad de reproducción global (sin VLC, para BoardProbe). El valor vivo
/// está en <c>SectorNode.GlobalRate</c>; la barra y los atajos (- / + / 1) pasan por acá.
///
/// Velocidades FIJAS y no un slider libre: es una herramienta de estudio (ver un gesto a la mitad,
/// a un cuarto), y saltar entre valores redondos es lo que se usa. 0,25× es el piso útil (abajo
/// de eso VLC estira el audio hasta volverlo ruido y el video pasa a cuadro por cuadro); 2× el
/// techo (arriba, con 8 sectores el decodificador no llega y se saltean cuadros).
/// </summary>
public static class PlaybackSpeed
{
    public static readonly double[] Steps = [0.25, 0.5, 0.75, 1, 1.25, 1.5, 2];

    public const double Normal = 1;

    /// <summary>Acota a [0,25 ; 2] y lo lleva al paso MÁS CERCANO (basura / NaN → 1×).</summary>
    public static double Clamp(double rate)
    {
        if (double.IsNaN(rate) || double.IsInfinity(rate)) return Normal;
        return Steps.MinBy(s => Math.Abs(s - rate));
    }

    /// <summary>El paso siguiente más lento; en el piso se queda.</summary>
    public static double Slower(double rate)
    {
        var i = Array.IndexOf(Steps, Clamp(rate));
        return Steps[Math.Max(0, i - 1)];
    }

    /// <summary>El paso siguiente más rápido; en el techo se queda.</summary>
    public static double Faster(double rate)
    {
        var i = Array.IndexOf(Steps, Clamp(rate));
        return Steps[Math.Min(Steps.Length - 1, i + 1)];
    }

    /// <summary>"1×", "0,5×", "1,25×" (cultura de la UI; las sondas pasan una fija).</summary>
    public static string Label(double rate, IFormatProvider? culture = null) =>
        Clamp(rate).ToString("0.##", culture ?? CultureInfo.CurrentCulture) + "×";

    /// <summary>
    /// Cuánto avanzó el MEDIA desde la última lectura real de VLC, estimado con el reloj de pared.
    /// ⚠ Escala por la velocidad: a 0,5× en 100 ms de reloj el clip avanza 50 ms. Sin esto la
    /// extrapolación del Tick corre el playhead al doble de lo real y el loop corta ANTES de B (y a
    /// 2×, después). El techo es de RELOJ (detecta un VLC colgado: buffering, disco lento), por eso
    /// se aplica antes de escalar.
    /// </summary>
    public static double ExtrapolatedMs(long wallElapsedMs, long maxWallMs, double rate) =>
        Math.Clamp(wallElapsedMs, 0, maxWallMs) * rate;
}
