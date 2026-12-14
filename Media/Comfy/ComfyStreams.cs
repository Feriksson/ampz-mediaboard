namespace AmpzMediaBoard.Media.Comfy;

/// <summary>Lecturas acotadas y que no tiran sobre un stream con seek, compartidas por los lectores de formato.</summary>
internal static class ComfyStreams
{
    /// <summary>
    /// Bloque más grande que se lee (y texto inflado más grande que se guarda). Un largo mayor se toma
    /// como corrupción: un largo roto no reserva gigas de memoria.
    /// </summary>
    public const int MaxBlockLength = 64 * 1024 * 1024;

    /// <summary>
    /// Abre el archivo para lecturas al azar. ⚠ <c>FileShare.ReadWrite | Delete</c>: VLC lo tiene abierto
    /// mientras suena, y el usuario tiene que poder moverlo o borrarlo con el board abierto.
    /// </summary>
    public static FileStream OpenRead(string filePath) =>
        new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096,
            FileOptions.RandomAccess);

    /// <summary>Llena <paramref name="buffer"/> desde <paramref name="position"/>; false si el stream termina antes.</summary>
    public static bool TryReadAt(Stream stream, long position, Span<byte> buffer)
    {
        if (position < 0 || position > stream.Length - buffer.Length) return false;
        stream.Position = position;
        return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;
    }

    /// <summary>Lee hasta el largo de <paramref name="buffer"/> (menos cerca del final). Devuelve los bytes leídos.</summary>
    public static int ReadAt(Stream stream, long position, Span<byte> buffer)
    {
        if (position < 0 || position >= stream.Length) return 0;
        stream.Position = position;
        return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    }

    /// <summary>Los <paramref name="length"/> bytes en <paramref name="position"/>; null si son demasiados o pasan el final.</summary>
    public static byte[]? ReadBlock(Stream stream, long position, long length)
    {
        if (length < 0 || length > MaxBlockLength) return null;
        var block = new byte[length];
        return TryReadAt(stream, position, block) ? block : null;
    }
}
