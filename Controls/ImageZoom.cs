namespace AmpzMediaBoard.Controls;

/// <summary>
/// Reglas PURAS del zoom de la IMAGEN de un sector (rueda sobre la foto o el video).
///
/// El estado es (zoom, centro) con el centro NORMALIZADO 0..1 sobre la imagen, no en píxeles: el
/// mismo estado sirve para una foto (transform de WPF sobre el rectángulo donde se dibuja) y para
/// un video (crop de VLC en píxeles del archivo), y sobrevive a que el archivo que suena cambie de
/// tamaño (el ping-pong genera a ≤ 720p) o a que el sector cambie de tamaño (expandir, F11).
///
/// "Rectángulo visible" = donde la imagen se ve de verdad dentro del sector (Uniform: con franjas
/// si la proporción no coincide). El ancla de la rueda y el arrastre se miden contra ESE
/// rectángulo, que es lo que el crop de VLC rellena (mismo aspecto que el original).
///
/// Sin WPF ni VLC: se prueba en <c>tools/BoardProbe</c> (caso 30).
/// </summary>
public static class ImageZoom
{
    public const double MaxZoom = 8;

    /// <summary>Factor por muesca de la rueda (120 de delta). Mismo paso que el track.</summary>
    public const double StepFactor = 1.25;

    public static double ClampZoom(double zoom) => double.IsFinite(zoom) ? Math.Clamp(zoom, 1, MaxZoom) : 1;

    public static double Step(double zoom, int wheelDelta) =>
        ClampZoom(zoom * Math.Pow(StepFactor, wheelDelta / 120.0));

    /// <summary>
    /// El centro acotado para que lo que se ve no salga de la imagen: con zoom z se ve 1/z de cada
    /// lado, así que el centro vive en [1/2z, 1 − 1/2z]. Con 1× es siempre 0,5.
    /// </summary>
    public static double ClampCenter(double zoom, double center)
    {
        var half = 0.5 / ClampZoom(zoom);
        return double.IsFinite(center) ? Math.Clamp(center, half, 1 - half) : 0.5;
    }

    /// <summary>Rectángulo donde se dibuja una imagen contenido×contenido dentro de vista×vista con Stretch=Uniform.</summary>
    public static (double X, double Y, double W, double H) FitRect(double viewW, double viewH, double contentW, double contentH)
    {
        if (viewW <= 0 || viewH <= 0 || contentW <= 0 || contentH <= 0) return (0, 0, Math.Max(0, viewW), Math.Max(0, viewH));
        var scale = Math.Min(viewW / contentW, viewH / contentH);
        var w = contentW * scale;
        var h = contentH * scale;
        return ((viewW - w) / 2, (viewH - h) / 2, w, h);
    }

    /// <summary>Un punto de la vista como fracción 0..1 del rectángulo visible (afuera = acotado al borde).</summary>
    public static (double X, double Y) ToRect((double X, double Y, double W, double H) rect, double px, double py) =>
        (rect.W > 0 ? Math.Clamp((px - rect.X) / rect.W, 0, 1) : 0.5,
         rect.H > 0 ? Math.Clamp((py - rect.Y) / rect.H, 0, 1) : 0.5);

    /// <summary>
    /// Centro nuevo al pasar de <paramref name="zoom"/> a <paramref name="newZoom"/> dejando bajo el
    /// cursor el MISMO punto de la imagen. <paramref name="ax"/>/<paramref name="ay"/>: el cursor como
    /// fracción del rectángulo visible (ver <see cref="ToRect"/>).
    /// Punto de la imagen bajo el cursor: c + (a − ½)/z. Se conserva: c' = c + (a − ½)(1/z − 1/z').
    /// </summary>
    public static (double X, double Y) ZoomAround(double zoom, double cx, double cy, double newZoom, double ax, double ay)
    {
        var z = ClampZoom(zoom);
        var nz = ClampZoom(newZoom);
        var k = 1 / z - 1 / nz;
        return (ClampCenter(nz, cx + (ax - 0.5) * k), ClampCenter(nz, cy + (ay - 0.5) * k));
    }

    /// <summary>
    /// Centro tras arrastrar la imagen <paramref name="dx"/>/<paramref name="dy"/> (fracción del
    /// rectángulo visible). Arrastrar a la derecha muestra lo que estaba a la IZQUIERDA (la imagen
    /// sigue a la mano), por eso resta.
    /// </summary>
    public static (double X, double Y) Pan(double zoom, double cx, double cy, double dx, double dy)
    {
        var z = ClampZoom(zoom);
        return (ClampCenter(z, cx - dx / z), ClampCenter(z, cy - dy / z));
    }

    /// <summary>
    /// Recorte para VLC en píxeles del archivo que suena, o null con 1× (sin recorte). Mismo aspecto
    /// que el original (w/h ≈ W/H): VLC escala el recorte al cuadro con Uniform, así que con el
    /// mismo aspecto llena exactamente el rectángulo que el usuario venía mirando.
    /// </summary>
    public static (int W, int H, int X, int Y)? Crop(double zoom, double cx, double cy, int videoW, int videoH)
    {
        var z = ClampZoom(zoom);
        if (z <= 1.0001 || videoW <= 0 || videoH <= 0) return null;
        var w = Math.Clamp((int)Math.Round(videoW / z), 1, videoW);
        var h = Math.Clamp((int)Math.Round(videoH / z), 1, videoH);
        var x = Math.Clamp((int)Math.Round(ClampCenter(z, cx) * videoW - w / 2.0), 0, videoW - w);
        var y = Math.Clamp((int)Math.Round(ClampCenter(z, cy) * videoH - h / 2.0), 0, videoH - h);
        return (w, h, x, y);
    }

    /// <summary>El recorte en el formato de VLC ("WxH+X+Y"): ancho×alto + izquierda + arriba.</summary>
    public static string CropGeometry((int W, int H, int X, int Y) crop) => $"{crop.W}x{crop.H}+{crop.X}+{crop.Y}";

    /// <summary>
    /// Transform de una FOTO: escala <c>z</c> que lleva el punto P de la imagen (el centro) al centro
    /// C del rectángulo visible: p ↦ C + z·(p − P). Devuelve (escala, desplazamiento X, Y) para una
    /// matriz [z 0 0 z dx dy]. Con 1× y centro ½ es la identidad.
    /// </summary>
    public static (double Scale, double OffsetX, double OffsetY) PhotoTransform(
        (double X, double Y, double W, double H) rect, double zoom, double cx, double cy)
    {
        var z = ClampZoom(zoom);
        var px = rect.X + ClampCenter(z, cx) * rect.W;
        var py = rect.Y + ClampCenter(z, cy) * rect.H;
        var centerX = rect.X + rect.W / 2;
        var centerY = rect.Y + rect.H / 2;
        return (z, centerX - z * px, centerY - z * py);
    }
}
