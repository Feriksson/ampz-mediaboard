using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace AmpzMediaBoard.Media.Comfy;

/// <summary>
/// Grafos de ComfyUI en los chunks de texto de un PNG (<c>tEXt</c>, <c>zTXt</c>, <c>iTXt</c>, comprimidos o
/// no) con clave <c>workflow</c> y <c>prompt</c> (lo que escribe el SaveImage de ComfyUI). Recorre solo los
/// chunks ANTERIORES a la imagen: corta en el primer <c>IDAT</c> (o <c>IEND</c>) y jamás decodifica
/// píxeles. Un chunk corrupto o gigante termina el recorrido con lo que ya se encontró.
/// </summary>
internal static class PngComfyMetadata
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>Lee desde el comienzo de un stream PNG (lo deja abierto). Funciona también sin seek.</summary>
    public static ComfyMetadata? Read(Stream stream)
    {
        Span<byte> header = stackalloc byte[8];
        if (!TryReadExactly(stream, header) || !header.SequenceEqual(Signature)) return null;

        var graphs = new ComfyGraphCollector();
        while (!graphs.IsComplete && TryReadExactly(stream, header))
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header[4..]);
            if (length > ComfyStreams.MaxBlockLength || type is "IDAT" or "IEND") break;

            if (type is not ("tEXt" or "zTXt" or "iTXt"))
            {
                if (!Skip(stream, length + 4L)) break;   // datos + CRC
                continue;
            }

            // Un largo que pasa el final del archivo = archivo cortado o corrupto: no se reserva nada.
            if (stream.CanSeek && stream.Position + length + 4L > stream.Length) break;

            var data = new byte[length];
            if (!TryReadExactly(stream, data) || !Skip(stream, 4)) break;

            if (ParseText(type, data) is ({ } key, { } text)) graphs.Offer(key, text);
        }

        return graphs.ToMetadata();
    }

    private static (string Key, string Text)? ParseText(string type, byte[] data)
    {
        var keyEnd = Array.IndexOf(data, (byte)0);
        if (keyEnd <= 0) return null;

        // ⚠ Clave EXACTA (como mediatagger): en PNG ComfyUI escribe siempre en minúscula.
        var key = Latin1.GetString(data, 0, keyEnd);
        if (key is not ("workflow" or "prompt")) return null;

        var rest = data.AsSpan(keyEnd + 1);
        string? text = type switch
        {
            "tEXt" => Latin1.GetString(rest),
            "zTXt" => rest.Length >= 1 && rest[0] == 0 ? Inflate(rest[1..], Latin1) : null,
            _ => ParseInternational(rest),
        };
        return text is null ? null : (key, text);
    }

    // iTXt después de la clave: flag de compresión, método, idioma \0, clave traducida \0, texto UTF-8.
    private static string? ParseInternational(ReadOnlySpan<byte> rest)
    {
        if (rest.Length < 2) return null;
        var compressed = rest[0];
        var method = rest[1];
        rest = rest[2..];
        for (var skip = 0; skip < 2; skip++)
        {
            var end = rest.IndexOf((byte)0);
            if (end < 0) return null;
            rest = rest[(end + 1)..];
        }

        return compressed switch
        {
            0 => Encoding.UTF8.GetString(rest),
            1 when method == 0 => Inflate(rest, Encoding.UTF8),
            _ => null,
        };
    }

    private static string? Inflate(ReadOnlySpan<byte> compressed, Encoding encoding)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > ComfyStreams.MaxBlockLength) return null;   // una bomba no es un workflow
                output.Write(buffer, 0, read);
            }
            return encoding.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        try
        {
            stream.ReadExactly(buffer);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    private static bool Skip(Stream stream, long count)
    {
        if (stream.CanSeek)
        {
            if (stream.Position + count > stream.Length) return false;
            stream.Seek(count, SeekOrigin.Current);
            return true;
        }

        var buffer = new byte[8192];
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) return false;
            count -= read;
        }
        return true;
    }
}
