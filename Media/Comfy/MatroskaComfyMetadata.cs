using System.Numerics;
using System.Text;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Grafos de ComfyUI en un Matroska o WebM: sus <c>Tags</c>, <c>SimpleTag</c> llamados <c>workflow</c> /
/// <c>prompt</c> (cualquier caja), o un <c>COMMENT</c> con un objeto JSON de esos miembros (VideoHelperSuite).
/// Los elementos de primer nivel del segmento se recorren con SEEK: los clusters (los datos) se saltean por
/// su tamaño, jamás se leen; tags detrás de un cluster de tamaño desconocido se encuentran por el
/// <c>SeekHead</c> si los lista.
/// </summary>
internal static class MatroskaComfyMetadata
{
    private const uint EbmlId = 0x1A45DFA3;
    private const uint SegmentId = 0x18538067;
    private const uint SeekHeadId = 0x114D9B74;
    private const uint SeekId = 0x4DBB;
    private const uint SeekIdId = 0x53AB;
    private const uint SeekPositionId = 0x53AC;
    private const uint TagsId = 0x1254C367;
    private const uint TagId = 0x7373;
    private const uint SimpleTagId = 0x67C8;
    private const uint TagNameId = 0x45A3;
    private const uint TagStringId = 0x4487;

    /// <summary>Lee desde el comienzo de un stream con seek (lo deja abierto); null sin seek.</summary>
    public static ComfyMetadata? Read(Stream stream)
    {
        if (!stream.CanSeek) return null;

        var end = stream.Length;
        if (Header(stream, 0) is not { Id: EbmlId, Size: >= 0 } ebml) return null;

        // El segmento: después del encabezado EBML (y de cualquier void).
        var position = ebml.DataStart + ebml.Size;
        Element? segment = null;
        while (Header(stream, position) is { } element)
        {
            if (element.Id == SegmentId) { segment = element; break; }
            if (element.Size < 0) break;
            position = element.DataStart + element.Size;
        }

        if (segment is not { } found) return null;

        var segmentStart = found.DataStart;
        var segmentEnd = found.Size < 0 ? end : Math.Min(end, segmentStart + found.Size);
        var graphs = new ComfyGraphCollector();
        HashSet<long> tagsRead = [];
        List<long> tagsListed = [];

        position = segmentStart;
        while (position < segmentEnd && !graphs.IsComplete && Header(stream, position) is { } element)
        {
            if (element.Id == TagsId)
            {
                ReadTags(stream, element, segmentEnd, graphs);
                tagsRead.Add(position);
            }
            else if (element.Id == SeekHeadId && element.Size >= 0
                     && ComfyStreams.ReadBlock(stream, element.DataStart, element.Size) is { } seekHead)
            {
                foreach (var listed in ListedTags(seekHead)) tagsListed.Add(segmentStart + listed);
            }

            // Un cluster (o lo que sea) de tamaño desconocido no se puede saltear: el recorrido termina ahí.
            if (element.Size < 0) break;
            position = element.DataStart + element.Size;
        }

        foreach (var listed in tagsListed)
        {
            if (graphs.IsComplete || listed >= segmentEnd || !tagsRead.Add(listed)) continue;
            if (Header(stream, listed) is { Id: TagsId } tags) ReadTags(stream, tags, segmentEnd, graphs);
        }

        return graphs.ToMetadata();
    }

    /// <param name="Size">Tamaño de los datos; -1 si es desconocido (llega al final del padre).</param>
    private readonly record struct Element(uint Id, long DataStart, long Size);

    private static Element? Header(Stream stream, long position)
    {
        Span<byte> buffer = stackalloc byte[12];
        var read = ComfyStreams.ReadAt(stream, position, buffer);
        if (!TryHeader(buffer[..read], out var id, out var size, out var headerLength)) return null;

        var dataStart = position + headerLength;
        return size >= 0 && size > stream.Length - dataStart
            ? new Element(id, dataStart, stream.Length - dataStart) // cortado: hasta el final del archivo
            : new Element(id, dataStart, size);
    }

    /// <summary>Un encabezado: ID (1-4 bytes, con el marcador) y tamaño (1-8 bytes; -1 si es desconocido).</summary>
    private static bool TryHeader(ReadOnlySpan<byte> data, out uint id, out long size, out int headerLength)
    {
        id = 0;
        size = 0;
        headerLength = 0;
        if (data.Length < 2 || data[0] == 0) return false;

        var idLength = BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (idLength > 4 || data.Length < idLength + 1 || data[idLength] == 0) return false;
        for (var i = 0; i < idLength; i++) id = (id << 8) | data[i];

        var sizeLength = BitOperations.LeadingZeroCount((uint)data[idLength]) - 23;
        if (data.Length < idLength + sizeLength) return false;

        long value = data[idLength] & (0xFF >> sizeLength);
        for (var i = 1; i < sizeLength; i++) value = (value << 8) | data[idLength + i];

        size = value == (1L << (7 * sizeLength)) - 1 ? -1 : value;
        headerLength = idLength + sizeLength;
        return true;
    }

    private static void ReadTags(Stream stream, Element tags, long segmentEnd, ComfyGraphCollector graphs)
    {
        var size = tags.Size < 0 ? segmentEnd - tags.DataStart : tags.Size;
        if (ComfyStreams.ReadBlock(stream, tags.DataStart, size) is not { } body) return;

        foreach (var (id, start, length) in Children(body))
        {
            if (id != TagId) continue;
            foreach (var (childId, childStart, childLength) in Children(body.AsMemory(start, length)))
            {
                if (childId == SimpleTagId) ReadSimpleTag(body.AsMemory(start + childStart, childLength), graphs);
            }
        }
    }

    // Un SimpleTag: TagName, TagString, y quizás SimpleTags anidados.
    private static void ReadSimpleTag(ReadOnlyMemory<byte> simpleTag, ComfyGraphCollector graphs)
    {
        string? name = null;
        string? value = null;
        foreach (var (id, start, length) in Children(simpleTag))
        {
            var data = simpleTag.Span.Slice(start, length);
            if (id == TagNameId) name = Encoding.UTF8.GetString(data).TrimEnd('\0');
            else if (id == TagStringId) value = Encoding.UTF8.GetString(data).TrimEnd('\0');
            else if (id == SimpleTagId) ReadSimpleTag(simpleTag.Slice(start, length), graphs);
        }

        if (name is not null && value is not null) graphs.OfferNamed(name, value);
    }

    // SeekHead: entradas Seek (SeekID, SeekPosition relativa a los datos del segmento); las posiciones de Tags.
    private static List<long> ListedTags(byte[] seekHead)
    {
        List<long> positions = [];
        foreach (var (id, start, length) in Children(seekHead))
        {
            if (id != SeekId) continue;

            uint seekId = 0;
            long seekPosition = -1;
            foreach (var (childId, childStart, childLength) in Children(seekHead.AsMemory(start, length)))
            {
                var data = seekHead.AsSpan(start + childStart, childLength);
                if (childId == SeekIdId && childLength is > 0 and <= 4) seekId = (uint)Unsigned(data);
                else if (childId == SeekPositionId && childLength is > 0 and <= 8) seekPosition = Unsigned(data);
            }

            if (seekId == TagsId && seekPosition >= 0) positions.Add(seekPosition);
        }

        return positions;
    }

    private static long Unsigned(ReadOnlySpan<byte> data)
    {
        long value = 0;
        foreach (var b in data) value = (value << 8) | b;
        return value;
    }

    // Los hijos de los datos de un elemento maestro (un tamaño desconocido o excesivo se corta al final).
    private static List<(uint Id, int Start, int Length)> Children(ReadOnlyMemory<byte> memory)
    {
        List<(uint, int, int)> children = [];
        var data = memory.Span;
        var offset = 0;
        while (offset < data.Length && TryHeader(data[offset..Math.Min(data.Length, offset + 12)], out var id, out var size, out var headerLength))
        {
            var start = offset + headerLength;
            var length = size < 0 || size > data.Length - start ? data.Length - start : (int)size;
            if (length < 0) break;
            children.Add((id, start, length));
            offset = start + length;
        }

        return children;
    }
}
