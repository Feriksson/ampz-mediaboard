namespace AmpzMediaBoard.Media;

public enum MediaKind
{
    None,
    /// <summary>Se reproduce con un MediaPlayer de VLC. Tiene transporte y zona de loop.</summary>
    Video,
    /// <summary>Se muestra fijo con un Image de WPF. No tiene transporte ni loop.</summary>
    Image,
    /// <summary>
    /// Solo sonido. Va por el MISMO MediaPlayer de VLC que el video (transporte, zona de loop,
    /// volumen, solo, correr una vez), pero sin superficie de video: el sector muestra un ícono y
    /// el nombre (ver SectorView). Sin ping-pong (el generado es mudo) ni efecto de foto.
    /// </summary>
    Audio,
}

public static class MediaKinds
{
    // Lo que VLC decodifica sin que le instales nada (trae sus propios codecs).
    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts",
        // OJO, decisión deliberada: el GIF va por VLC, NO por el Image de WPF.
        // ¿Por qué? Porque el Image de WPF NO anima GIFs — te muestra el primer frame y listo.
        // Mandándolo por VLC se anima Y encima te queda la zona de loop funcionando gratis.
        ".gif",
    };

    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff",
    };

    // Audio: VLC trae sus propios decoders para todos. ALAC viaja dentro de .m4a (no tiene
    // extensión propia). ⚠ .ogg puede traer video Theora: igual se trata como audio (la extensión
    // de video de Ogg es .ogv) y SectorNode le pide a VLC ":no-video", así que suena y nada más.
    // MIDI queda AFUERA a propósito: VLC lo reproduce solo con un soundfont instalado aparte, y
    // un formato que "a veces suena" es peor que uno que el diálogo no ofrece.
    private static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".ogg", ".oga", ".opus", ".m4a", ".aac", ".wma",
        ".aiff", ".aif", ".ac3", ".mka", ".ape", ".wv",
    };

    public static MediaKind FromPath(string path)
    {
        var ext = Path.GetExtension(path);
        if (VideoExt.Contains(ext)) return MediaKind.Video;
        if (AudioExt.Contains(ext)) return MediaKind.Audio;
        if (ImageExt.Contains(ext)) return MediaKind.Image;
        return MediaKind.None;
    }

    /// <summary>
    /// ¿Lo reproduce un MediaPlayer de VLC? Video y audio comparten TODO el camino de
    /// reproducción (latido, zona de loop, correr una vez, volumen/solo). Es el chequeo que antes
    /// era "== Video" repartido por el código: centralizarlo evita que un sitio se olvide del audio.
    /// </summary>
    public static bool IsPlayable(MediaKind kind) => kind is MediaKind.Video or MediaKind.Audio;

    /// <summary>
    /// ¿Admite el loop ida y vuelta? Solo video: ffmpeg genera el ida y vuelta con <c>-an</c>
    /// (sin audio), así que en un audio sería convertirlo en silencio.
    /// </summary>
    public static bool SupportsPingPong(MediaKind kind) => kind == MediaKind.Video;

    /// <summary>¿Este archivo lo podemos aceptar en un sector? Lo usa el drag&amp;drop.</summary>
    public static bool IsSupported(string path) => FromPath(path) != MediaKind.None;

    /// <summary>
    /// Filtro para los diálogos de "elegir archivo". Se DERIVA de las mismas listas de arriba:
    /// si mañana se agrega un formato, el diálogo lo ofrece solo. Escribirlo a mano sería un
    /// segundo lugar donde declarar lo mismo, y el día que se desincronicen el usuario ve un
    /// archivo en el diálogo que la app después rechaza (o al revés, que es peor).
    /// </summary>
    public static string DialogFilter { get; } = BuildFilter();

    private static string BuildFilter()
    {
        static string Patterns(IEnumerable<string> ext) => string.Join(";", ext.Select(e => "*" + e));

        var todos = Patterns(VideoExt.Concat(AudioExt).Concat(ImageExt));
        return $"Media ({todos})|{todos}"
             + $"|Video|{Patterns(VideoExt)}"
             + $"|Audio|{Patterns(AudioExt)}"
             + $"|Imágenes|{Patterns(ImageExt)}"
             + "|Todos los archivos|*.*";
    }
}
