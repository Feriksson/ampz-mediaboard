using System.Buffers.Binary;
using AmpzMediaBoard.Persistence;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>Los formatos de los que se puede leer un grafo de ComfyUI.</summary>
public enum ComfyMediaFormat
{
    Unknown,
    Png,
    Jpeg,
    Webp,
    IsoMedia,
    Matroska,
}

/// <summary>
/// Lee los grafos de ComfyUI de CUALQUIER media: el formato lo dicen los primeros bytes (⚠ nunca la
/// extensión: un .mp4 renombrado a .png se lee igual) y se usa el lector que corresponde (chunks de
/// texto PNG, metadata MP4/MOV, tags Matroska/WebM, EXIF de WebP/JPEG). Solo BCL, sin ffmpeg: no
/// decodifica nada, lee metadata con seek. Otro formato, o un archivo corrupto, no tiene grafo.
///
/// Portado de ampz-mediatagger (Infrastructure/Comfy), copiado: no hay código compartido entre apps.
/// </summary>
public static class ComfyMetadataReader
{
    // Cajas de primer nivel con las que puede arrancar un ISO media (MP4, MOV, M4V).
    private static readonly HashSet<string> IsoFirstBoxes = ["ftyp", "moov", "mdat", "free", "skip", "wide", "pnot"];

    /// <summary>Los grafos del archivo, o null si no tiene. Tira si el archivo no se puede abrir o leer.</summary>
    public static ComfyMetadata? Read(string filePath)
    {
        using var stream = ComfyStreams.OpenRead(filePath);
        return Read(stream);
    }

    /// <summary>
    /// Desde el comienzo de un stream (lo deja abierto). Sin seek solo se lee PNG. Un archivo mal formado
    /// no tiene grafo (null); uno ilegible sigue tirando (IOException).
    /// </summary>
    public static ComfyMetadata? Read(Stream stream)
    {
        if (!stream.CanSeek) return PngComfyMetadata.Read(stream);

        Span<byte> head = stackalloc byte[12];
        var format = Detect(head[..ComfyStreams.ReadAt(stream, 0, head)]);
        stream.Position = 0;
        try
        {
            return format switch
            {
                ComfyMediaFormat.Png => PngComfyMetadata.Read(stream),
                ComfyMediaFormat.Jpeg or ComfyMediaFormat.Webp => ExifComfyMetadata.Read(stream),
                ComfyMediaFormat.IsoMedia => Mp4ComfyMetadata.Read(stream),
                ComfyMediaFormat.Matroska => MatroskaComfyMetadata.Read(stream),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>El formato a partir de los primeros bytes (alcanzan 12).</summary>
    public static ComfyMediaFormat Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return ComfyMediaFormat.Png;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return ComfyMediaFormat.Jpeg;
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
            return ComfyMediaFormat.Webp;
        if (head.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(head) == 0x1A45DFA3)
            return ComfyMediaFormat.Matroska;
        if (head.Length >= 8 && IsoFirstBoxes.Contains(System.Text.Encoding.ASCII.GetString(head[4..8])))
            return ComfyMediaFormat.IsoMedia;
        return ComfyMediaFormat.Unknown;
    }
}

/// <summary>
/// Lectura de la metadata FUERA del hilo de UI, con caché. Una sola instancia para toda la app (la usan
/// todos los sectores de todas las pestañas + panel y el explorador): un mismo archivo en dos sectores,
/// intercambiar, fijar o re-montar no lo vuelven a leer.
///
/// Clave = (ruta en mayúsculas, tamaño, mtime): si el archivo cambia en disco (ComfyUI lo reescribe), la
/// clave cambia y se relee. LRU de <see cref="Capacity"/> entradas: los grafos pesan decenas de KB, no
/// hace falta más. NUNCA tira: un error de lectura deja asentado el porqué (crash log <c>[comfy]</c> +
/// DiagLog) y se comporta como "sin metadata".
/// </summary>
public static class ComfyMetadataCache
{
    public const int Capacity = 64;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<(string Path, long Size, DateTime Modified), LinkedListNode<Entry>> Map = [];
    private static readonly LinkedList<Entry> Order = [];

    private sealed record Entry((string Path, long Size, DateTime Modified) Key, ComfyMetadata? Metadata);

    /// <summary>Cuántas lecturas REALES del archivo se hicieron (para la sonda: probar que el caché sirve).</summary>
    public static int DiskReads { get; private set; }

    /// <summary>Los grafos de un archivo, leídos en el pool; null si no tiene, no existe o no se pudo leer.</summary>
    public static Task<ComfyMetadata?> ReadAsync(string filePath, CancellationToken ct = default) =>
        Task.Run(() => ReadCached(filePath), ct);

    /// <summary>Lo mismo, sincrónico (para la sonda y para hilos que ya están fuera de la UI).</summary>
    public static ComfyMetadata? ReadCached(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return null;

            var key = (info.FullName.ToUpperInvariant(), info.Length, info.LastWriteTimeUtc);
            lock (Gate)
            {
                if (Map.TryGetValue(key, out var hit))
                {
                    Order.Remove(hit);
                    Order.AddFirst(hit);
                    return hit.Value.Metadata;
                }
            }

            var started = Environment.TickCount64;
            var metadata = ComfyMetadataReader.Read(filePath);
            DiagLog.Write($"comfy {Path.GetFileName(filePath)} workflow={metadata?.Workflow is not null} prompt={metadata?.Prompt is not null} {Environment.TickCount64 - started}ms");

            lock (Gate)
            {
                DiskReads++;
                if (!Map.ContainsKey(key))
                {
                    Map[key] = Order.AddFirst(new Entry(key, metadata));
                    while (Order.Count > Capacity)
                    {
                        Map.Remove(Order.Last!.Value.Key);
                        Order.RemoveLast();
                    }
                }
            }
            return metadata;
        }
        catch (Exception ex)
        {
            LogFailure(filePath, ex);
            return null;
        }
    }

    /// <summary>Vacía el caché (para la sonda).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Map.Clear();
            Order.Clear();
            DiskReads = 0;
        }
    }

    /// <summary>Por qué no hubo metadata, sin voltear nada: como la onda del audio.</summary>
    public static void LogFailure(string sourcePath, Exception ex)
    {
        DiagLog.Write($"comfy error {sourcePath}: {ex.Message.Replace(Environment.NewLine, " | ")}");
        try
        {
            File.AppendAllText(AppPaths.CrashLog,
                $"""

                ===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [comfy] =====
                {sourcePath}
                {ex}

                """);
        }
        catch
        {
            // Si ni el log se puede escribir, no hay nada más que hacer.
        }
    }
}
