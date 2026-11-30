namespace AmpzMediaBoard.Media;

/// <summary>
/// Reglas PURAS de la onda del track (audio): qué se le pide a ffmpeg, cómo se reducen las muestras
/// a picos y cómo se arma la clave del caché. Sin proceso, sin disco: se prueban en BoardProbe 28.
/// Lo impuro (lanzar ffmpeg, leer su salida, cachear) vive en <see cref="WaveformExtractor"/>.
/// </summary>
public static class WaveformMath
{
    /// <summary>
    /// Picos finales. ~1500 alcanzan de sobra para un sector de pantalla completa en 1080p (la
    /// timeline mide menos que eso) y pesan 6 KB: el dibujo los reduce otra vez al ancho real.
    /// </summary>
    public const int BucketCount = 1500;

    /// <summary>
    /// Frecuencia a la que ffmpeg entrega el PCM. 8 kHz mono es basura para ESCUCHAR pero sobra para
    /// la ENVOLVENTE: una hora son 57 MB que pasan por un pipe y nunca se guardan enteros.
    /// </summary>
    public const int SampleRate = 8000;

    /// <summary>
    /// Muestras por bloque intermedio (10 ms a 8 kHz). El largo total no se conoce hasta el final
    /// del stream, así que no se puede repartir en <see cref="BucketCount"/> sobre la marcha: se
    /// guarda un pico por bloque (una hora = 360 000 floats, 1,4 MB) y se reparte al terminar.
    /// </summary>
    public const int BlockSamples = 80;

    /// <summary>
    /// Argumentos de ffmpeg: decodificar SOLO el audio a PCM 16 bit mono por stdout ("-"). Sin
    /// archivo intermedio, sin video (-vn: un mka con portada no gasta nada en decodificarla).
    /// -nostdin: ffmpeg no se queda esperando teclas de un stdin que nadie le da.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string sourcePath) =>
    [
        "-v", "error", "-nostdin",
        "-i", sourcePath,
        "-vn", "-sn", "-dn",
        "-ac", "1", "-ar", SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-f", "s16le", "-",
    ];

    /// <summary>
    /// Clave del caché en memoria: el MISMO archivo (ruta sin distinguir mayúsculas, como Windows)
    /// en la MISMA versión (fecha de modificación). Reemplazar el archivo en disco invalida la onda.
    /// </summary>
    public static string CacheKey(string fullPath, DateTime lastWriteUtc) =>
        $"{fullPath.ToUpperInvariant()}|{lastWriteUtc.Ticks}";

    /// <summary>
    /// Reduce <paramref name="values"/> a <paramref name="buckets"/> picos tomando el MÁXIMO de cada
    /// tramo (no el promedio: un golpe corto tiene que verse aunque caiga en medio de silencio). Si
    /// hay menos valores que tramos, devuelve los que hay: no se inventan puntos.
    /// </summary>
    public static float[] Bucket(IReadOnlyList<float> values, int buckets)
    {
        if (values.Count == 0 || buckets <= 0) return [];
        var n = Math.Min(buckets, values.Count);
        var result = new float[n];
        for (var b = 0; b < n; b++)
        {
            // Tramos por proporción (no por división entera fija): con 1501 valores en 1500 tramos
            // ninguno queda vacío ni el último se lleva todo el resto.
            var from = (int)((long)b * values.Count / n);
            var to = (int)((long)(b + 1) * values.Count / n);
            var max = 0f;
            for (var i = from; i < to; i++) max = Math.Max(max, values[i]);
            result[b] = max;
        }
        return result;
    }

    /// <summary>
    /// Escala para que el pico más alto valga 1: la onda es para ver la FORMA (dónde está el golpe,
    /// dónde el silencio), no el volumen absoluto — un tema masterizado bajito tiene que leerse igual.
    /// Todo silencio queda en ceros (no se divide por cero ni se inventa forma).
    /// </summary>
    public static float[] Normalize(float[] peaks)
    {
        var max = 0f;
        foreach (var p in peaks) max = Math.Max(max, p);
        if (max <= 0) return (float[])peaks.Clone();
        var result = new float[peaks.Length];
        for (var i = 0; i < peaks.Length; i++) result[i] = Math.Clamp(peaks[i] / max, 0f, 1f);
        return result;
    }

    /// <summary>
    /// Va recibiendo el PCM s16le a pedazos (como llegan del pipe, de cualquier largo y hasta
    /// partidos a la mitad de una muestra) y guarda un pico absoluto por bloque. Al final,
    /// <see cref="Finish"/> reparte en tramos y normaliza.
    /// </summary>
    public sealed class Accumulator
    {
        private readonly List<float> _blocks = [];
        private int _inBlock;
        private float _blockMax;
        private int _carry = -1;   // byte bajo de una muestra que quedó partida entre dos lecturas

        public long Samples { get; private set; }

        public void Add(ReadOnlySpan<byte> pcm)
        {
            var i = 0;
            if (_carry >= 0 && pcm.Length > 0)
            {
                Push((short)(_carry | (pcm[0] << 8)));
                _carry = -1;
                i = 1;
            }
            for (; i + 1 < pcm.Length; i += 2) Push((short)(pcm[i] | (pcm[i + 1] << 8)));
            if (i < pcm.Length) _carry = pcm[i];
        }

        private void Push(short sample)
        {
            // ⚠ Por int: Math.Abs(short.MinValue) desborda (no existe +32768 en un short).
            var abs = Math.Abs((int)sample) / 32768f;
            if (abs > _blockMax) _blockMax = abs;
            Samples++;
            if (++_inBlock < BlockSamples) return;
            _blocks.Add(_blockMax);
            _inBlock = 0;
            _blockMax = 0;
        }

        /// <summary>Picos finales, normalizados 0..1. Vacío si no llegó ni una muestra.</summary>
        public float[] Finish(int buckets = BucketCount)
        {
            if (_inBlock > 0)
            {
                _blocks.Add(_blockMax);
                _inBlock = 0;
                _blockMax = 0;
            }
            return Normalize(Bucket(_blocks, buckets));
        }
    }
}
