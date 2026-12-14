using System.Buffers.Binary;
using System.Text;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Grafos de ComfyUI en un archivo ISO base media (MP4, MOV, M4V). El SaveVideo de ComfyUI los escribe como
/// metadata QuickTime: <c>moov/udta/meta</c> con <c>keys</c> <c>mdta</c> llamadas <c>workflow</c> y
/// <c>prompt</c> y sus items de <c>ilst</c>. Un <c>comment</c> (item <c>©cmt</c>, o clave <c>comment</c>) con
/// un objeto JSON de miembros workflow/prompt también (VideoHelperSuite). Las cajas de primer nivel se
/// recorren con SEEK: solo se leen user data y metadata de <c>moov</c>, nunca los datos (<c>mdat</c>), estén
/// donde estén — un video de 2 GB no se lee entero.
/// </summary>
internal static class Mp4ComfyMetadata
{
    private const uint CommentType = 0xA9636D74; // "©cmt"

    /// <summary>Lee desde el comienzo de un stream con seek (lo deja abierto); null sin seek.</summary>
    public static ComfyMetadata? Read(Stream stream)
    {
        if (!stream.CanSeek) return null;

        var graphs = new ComfyGraphCollector();
        foreach (var top in Boxes(stream, 0, stream.Length))
        {
            if (top.Type != "moov") continue;

            foreach (var child in Boxes(stream, top.Start, top.Start + top.Length))
            {
                if (child.Type is not ("udta" or "meta") || ComfyStreams.ReadBlock(stream, child.Start, child.Length) is not { } body)
                    continue;

                if (child.Type == "udta") ReadUserData(body, graphs);
                else ReadMeta(body, graphs);
            }

            break; // un archivo tiene UNA caja de película
        }

        return graphs.ToMetadata();
    }

    private readonly record struct StreamBox(string Type, long Start, long Length);

    // Una caja que pasa el final del stream (archivo cortado) se recorta al final y termina el recorrido.
    private static IEnumerable<StreamBox> Boxes(Stream stream, long start, long end)
    {
        var header = new byte[16];
        var position = start;
        while (end - position >= 8)
        {
            if (!ComfyStreams.TryReadAt(stream, position, header.AsSpan(0, 8))) yield break;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.Latin1.GetString(header, 4, 4);
            var headerLength = 8;
            if (size == 1)
            {
                if (end - position < 16 || !ComfyStreams.TryReadAt(stream, position + 8, header.AsSpan(8, 8))) yield break;
                var large = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                size = large > long.MaxValue ? long.MaxValue : (long)large;
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = end - position; // hasta el final del archivo
            }

            if (size < headerLength) yield break;

            var truncated = size > end - position;
            yield return new StreamBox(type, position + headerLength, (truncated ? end - position : size) - headerLength);
            if (truncated) yield break;
            position += size;
        }
    }

    /// <summary>La siguiente caja de <paramref name="data"/> desde <paramref name="offset"/> (recortada si está cortada).</summary>
    private static bool NextBox(ReadOnlySpan<byte> data, ref int offset, out uint type, out int start, out int length)
    {
        type = 0;
        start = length = 0;
        if (data.Length - offset < 8) return false;

        long size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
        type = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
        var headerLength = 8;
        if (size == 1)
        {
            if (data.Length - offset < 16) return false;
            var large = BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
            size = large > int.MaxValue ? int.MaxValue : (long)large;
            headerLength = 16;
        }
        else if (size == 0)
        {
            size = data.Length - offset;
        }

        if (size < headerLength) return false;

        size = Math.Min(size, data.Length - offset);
        start = offset + headerLength;
        length = (int)size - headerLength;
        offset += (int)size;
        return true;
    }

    private static uint Code(string type) => BinaryPrimitives.ReadUInt32BigEndian(Encoding.Latin1.GetBytes(type));

    private static readonly uint Meta = Code("meta"), Keys = Code("keys"), ItemList = Code("ilst"), Data = Code("data"),
        Freeform = Code("----"), Name = Code("name");

    // moov/udta: la caja de metadata, o un comentario QuickTime clásico.
    private static void ReadUserData(ReadOnlySpan<byte> udta, ComfyGraphCollector graphs)
    {
        var offset = 0;
        while (NextBox(udta, ref offset, out var type, out var start, out var length))
        {
            var body = udta.Slice(start, length);
            if (type == Meta) ReadMeta(body, graphs);
            else if (type == CommentType && ClassicText(body) is { } comment) graphs.OfferComment(comment);
        }
    }

    // En MP4 es una full box (versión y flags primero), en QuickTime una caja simple: los hijos empiezan
    // donde empieza una caja sana.
    private static void ReadMeta(ReadOnlySpan<byte> meta, ComfyGraphCollector graphs)
    {
        var children = LooksLikeBox(meta) ? meta : meta.Length >= 4 ? meta[4..] : [];
        List<string> keys = [];
        ReadOnlySpan<byte> items = [];
        var offset = 0;
        while (NextBox(children, ref offset, out var type, out var start, out var length))
        {
            if (type == Keys) keys = ReadKeys(children.Slice(start, length));
            else if (type == ItemList) items = children.Slice(start, length);
        }

        ReadItems(items, keys, graphs);
    }

    // keys: versión y flags, cantidad, después entradas (tamaño, namespace, nombre).
    private static List<string> ReadKeys(ReadOnlySpan<byte> body)
    {
        List<string> keys = [];
        if (body.Length < 8) return keys;

        var count = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        var offset = 8;
        for (var i = 0; i < count && body.Length - offset >= 8; i++)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(body[offset..]);
            if (size < 8 || size > body.Length - offset) break;
            keys.Add(Encoding.UTF8.GetString(body.Slice(offset + 8, (int)size - 8)));
            offset += (int)size;
        }

        return keys;
    }

    // ilst: el tipo de un item es el índice (base 1) de su clave (mdta), un átomo clásico (©cmt), o "----"
    // (libre, con nombre); el valor está en su caja data.
    private static void ReadItems(ReadOnlySpan<byte> items, List<string> keys, ComfyGraphCollector graphs)
    {
        var offset = 0;
        while (NextBox(items, ref offset, out var type, out var start, out var length))
        {
            var item = items.Slice(start, length);
            string? name = type >= 1 && type <= keys.Count ? keys[(int)type - 1]
                : type == CommentType ? "comment"
                : type == Freeform ? FreeformName(item)
                : null;
            if (name is not null && DataText(item) is { } text) graphs.OfferNamed(name, text);
            if (graphs.IsComplete) return;
        }
    }

    private static string? FreeformName(ReadOnlySpan<byte> item)
    {
        var offset = 0;
        while (NextBox(item, ref offset, out var type, out var start, out var length))
        {
            if (type == Name && length >= 4) return Encoding.UTF8.GetString(item.Slice(start + 4, length - 4));
        }
        return null;
    }

    // data: versión, tipo de 24 bits (1 = UTF-8; 0 = implícito, se toma como texto), locale, y el valor.
    private static string? DataText(ReadOnlySpan<byte> item)
    {
        var offset = 0;
        while (NextBox(item, ref offset, out var type, out var start, out var length))
        {
            if (type != Data || length < 8) continue;
            var kind = BinaryPrimitives.ReadUInt32BigEndian(item[start..]) & 0xFFFFFF;
            return kind is 0 or 1 ? Encoding.UTF8.GetString(item.Slice(start + 8, length - 8)) : null;
        }
        return null;
    }

    // Un texto de user data QuickTime: una caja data (estilo iTunes), o su largo, un código de idioma y el texto.
    private static string? ClassicText(ReadOnlySpan<byte> body)
    {
        if (LooksLikeBox(body)) return DataText(body);
        if (body.Length < 4) return null;
        var length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(body), body.Length - 4);
        return Encoding.UTF8.GetString(body.Slice(4, length));
    }

    // Un encabezado de caja que entra en los datos, con un tipo imprimible.
    private static bool LooksLikeBox(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return false;
        var size = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (size < 8 || size > data.Length) return false;
        foreach (var b in data.Slice(4, 4))
        {
            if (b is (< 0x20 or > 0x7E) and not 0xA9) return false;
        }
        return true;
    }
}
