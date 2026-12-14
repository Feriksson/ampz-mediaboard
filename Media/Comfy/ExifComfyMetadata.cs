using System.Buffers.Binary;
using System.Text;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Grafos de ComfyUI en el EXIF de un WebP (chunk <c>EXIF</c>) o un JPEG (segmento <c>APP1</c> <c>Exif</c>).
/// ComfyUI escribe cada grafo como un texto del IFD0 de la forma <c>workflow:{json}</c> / <c>prompt:{json}</c>
/// (en Make, Model, ImageDescription…): se lee cualquier texto del IFD0 con esa forma, en los dos órdenes
/// de bytes. Un comentario JPEG (<c>COM</c>) con un objeto JSON de miembros workflow/prompt también.
/// Solo metadata: en JPEG el recorrido corta en los datos de imagen (<c>SOS</c>).
/// </summary>
internal static class ExifComfyMetadata
{
    private static readonly byte[] ExifHeader = "Exif\0\0"u8.ToArray();

    /// <summary>Lee desde el comienzo de un WebP o JPEG con seek (lo deja abierto); null para otra cosa.</summary>
    public static ComfyMetadata? Read(Stream stream)
    {
        if (!stream.CanSeek) return null;

        Span<byte> head = stackalloc byte[12];
        var read = ComfyStreams.ReadAt(stream, 0, head);
        var graphs = new ComfyGraphCollector();
        if (read == 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
            ReadWebp(stream, graphs);
        else if (read >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            ReadJpeg(stream, graphs);
        else
            return null;

        return graphs.ToMetadata();
    }

    // Chunks RIFF después del encabezado: FourCC, tamaño little-endian, datos rellenados a largo par.
    private static void ReadWebp(Stream stream, ComfyGraphCollector graphs)
    {
        Span<byte> header = stackalloc byte[8];
        var position = 12L;
        while (!graphs.IsComplete && ComfyStreams.TryReadAt(stream, position, header))
        {
            var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (header[..4].SequenceEqual("EXIF"u8) && ComfyStreams.ReadBlock(stream, position + 8, size) is { } exif)
                ReadTiff(exif.AsSpan().StartsWith(ExifHeader) ? exif.AsSpan(ExifHeader.Length) : exif, graphs);
            position += 8 + size + (size & 1);
        }
    }

    // Segmentos JPEG: 0xFF, marcador, largo big-endian (se cuenta a sí mismo), datos; hasta el scan o el final.
    private static void ReadJpeg(Stream stream, ComfyGraphCollector graphs)
    {
        Span<byte> header = stackalloc byte[4];
        var position = 2L;
        while (!graphs.IsComplete && ComfyStreams.TryReadAt(stream, position, header[..2]))
        {
            if (header[0] != 0xFF) return;

            var marker = header[1];
            if (marker == 0xFF) { position++; continue; }                                  // relleno
            if (marker is 0x01 or 0xD8 or (>= 0xD0 and <= 0xD7)) { position += 2; continue; }   // sin largo

            if (marker is 0xD9 or 0xDA || !ComfyStreams.TryReadAt(stream, position + 2, header[2..4])) return;

            var length = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
            if (length < 2) return;

            if (marker is 0xE1 or 0xFE && ComfyStreams.ReadBlock(stream, position + 4, length - 2) is { } data)
            {
                if (marker == 0xFE) graphs.OfferComment(Encoding.UTF8.GetString(data).TrimEnd('\0'));
                else if (data.AsSpan().StartsWith(ExifHeader)) ReadTiff(data.AsSpan(ExifHeader.Length), graphs);
            }

            position += 2 + length;
        }
    }

    // TIFF: orden ("II"/"MM"), 42, offset del IFD0; IFD0: cantidad, entradas de 12 bytes (tag, tipo, cantidad,
    // valor u offset). Los textos (BYTE, ASCII, UNDEFINED) con forma "clave:valor" se ofrecen.
    private static void ReadTiff(ReadOnlySpan<byte> tiff, ComfyGraphCollector graphs)
    {
        if (tiff.Length < 8) return;

        bool little;
        if (tiff[0] == 'I' && tiff[1] == 'I') little = true;
        else if (tiff[0] == 'M' && tiff[1] == 'M') little = false;
        else return;

        if (U16(tiff[2..], little) != 42) return;

        var ifd = U32(tiff[4..], little);
        if (ifd > tiff.Length - 2) return;

        var count = U16(tiff[(int)ifd..], little);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + i * 12;
            if (entry > tiff.Length - 12) return;

            var type = U16(tiff[(entry + 2)..], little);
            var length = U32(tiff[(entry + 4)..], little);
            if (type is not (1 or 2 or 7) || length == 0 || length > tiff.Length) continue;

            ReadOnlySpan<byte> value;
            if (length <= 4)
            {
                value = tiff.Slice(entry + 8, (int)length);
            }
            else
            {
                var offset = U32(tiff[(entry + 8)..], little);
                if (offset > tiff.Length - length) continue;
                value = tiff.Slice((int)offset, (int)length);
            }

            var text = Encoding.UTF8.GetString(value).TrimEnd('\0');
            var colon = text.IndexOf(':');
            if (colon > 0) graphs.Offer(text[..colon].Trim(), text[(colon + 1)..]);
        }
    }

    private static ushort U16(ReadOnlySpan<byte> data, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint U32(ReadOnlySpan<byte> data, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
}
