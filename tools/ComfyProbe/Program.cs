// OJO: los ImplicitUsings de un proyecto WPF NO incluyen System.IO (mismo gotcha del CLAUDE.md).
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AmpzMediaBoard.Media.Comfy;

// Pruebas del LECTOR de metadata de ComfyUI sobre binarios sinteticos (portadas de los tests de
// ampz-mediatagger: MediaComfyMetadataReaderTests + PngComfyMetadataReaderTests). Deterministicas,
// sin archivos reales. Con argumentos, ademas lee esos archivos y muestra lo que encontro.

internal static partial class Program
{
    private static int _fallos;

    private const string Workflow = """{"last_node_id":9,"nodes":[{"id":3,"type":"KSampler","widgets_values":[42,"fixed",20]}],"links":[],"version":0.4}""";
    private const string Prompt = """{"3":{"class_type":"KSampler","inputs":{"seed":42,"steps":20}},"6":{"class_type":"CLIPTextEncode","inputs":{"text":"a café at night"}}}""";

    [STAThread]
    private static int Main(string[] args)
    {
        Png();
        Mp4Casos();
        MatroskaCasos();
        ExifCasos();
        DeteccionYRobustez();
        NaNEInfinity();
        Cache();
        CasosPosteriores();

        foreach (var path in args) Releer(path);

        Console.WriteLine();
        Console.WriteLine(_fallos == 0 ? "=== TODO OK ===" : $"=== {_fallos} FALLO(S) ===");
        return _fallos == 0 ? 0 : 1;
    }

    /// <summary>Punto de extension: los casos de las tareas siguientes (explorador, campos fijados).</summary>
    static partial void CasosPosteriores();

    private static void Check(string que, bool ok)
    {
        Console.WriteLine($"  [{(ok ? "OK " : "MAL")}] {que}");
        if (!ok) _fallos++;
    }

    private static ComfyMetadata? Leer(byte[] bytes) => ComfyMetadataReader.Read(new MemoryStream(bytes));

    private static bool Ambos(ComfyMetadata? m) => m?.Workflow == Workflow && m?.Prompt == Prompt;

    // ── Archivos reales: lectura de control a mano (no se commitean, no se copian) ──
    private static void Releer(string path)
    {
        Console.WriteLine();
        Console.WriteLine($"=== ARCHIVO REAL: {Path.GetFileName(path)} ===");
        try
        {
            using var s = File.OpenRead(path);
            Span<byte> head = stackalloc byte[12];
            var n = s.Read(head);
            Console.WriteLine($"  formato: {ComfyMetadataReader.Detect(head[..n])}");
        }
        catch (Exception ex) { Console.WriteLine($"  no se pudo abrir: {ex.Message}"); return; }

        var m = ComfyMetadataCache.ReadCached(path);
        Console.WriteLine($"  workflow: {(m?.Workflow is { } w ? $"{w.Length} chars" : "no")}  prompt: {(m?.Prompt is { } p ? $"{p.Length} chars" : "no")}");
        ReleerPosterior(path, m);
    }

    static partial void ReleerPosterior(string path, ComfyMetadata? m);

    // ════════════════════════════════ PNG ════════════════════════════════

    private static void Png()
    {
        Console.WriteLine("=== 1. PNG: tEXt / zTXt / iTXt, SOLO ANTES DE LA IMAGEN ===");

        var m = Leer(new PngBuilder().Text("prompt", Prompt).Text("workflow", Workflow).ImageData().End().ToArray());
        Check("tEXt da los dos grafos sin tocar", Ambos(m));

        m = Leer(new PngBuilder().CompressedText("workflow", Workflow).ImageData().End().ToArray());
        Check("zTXt se infla", m?.Workflow == Workflow && m.Prompt is null);

        foreach (var comprimido in new[] { false, true })
        {
            m = Leer(new PngBuilder().InternationalText("prompt", Prompt, comprimido, "en", "prompt").ImageData().End().ToArray());
            Check($"iTXt {(comprimido ? "comprimido" : "plano")} se lee en UTF-8", m?.Prompt == Prompt && m.Prompt!.Contains("café"));
        }

        Check("otras claves se ignoran",
            Leer(new PngBuilder().Text("parameters", "a prompt, Steps: 20").Text("Software", "Paint").ImageData().End().ToArray()) is null);

        m = Leer(new PngBuilder().Text("workflow", "{not json").Text("prompt", "42").Text("prompt", Prompt).ImageData().End().ToArray());
        Check("un texto que no es JSON (o un escalar) se ignora", m?.Workflow is null && m?.Prompt == Prompt);

        Check("chunks despues de la imagen NO se leen",
            Leer(new PngBuilder().ImageData().Text("workflow", Workflow).End().ToArray()) is null);

        Check("un JPEG no es PNG ni tiene grafo", Leer([0xFF, 0xD8, 0xFF, 0xE0, .. "JFIF workflow {}"u8.ToArray()]) is null);
        Check("un archivo vacio no tiene grafo", Leer([]) is null);

        var entero = new PngBuilder().Text("workflow", Workflow).Text("prompt", Prompt).ImageData().End().ToArray();
        m = Leer(entero.AsSpan(0, entero.Length - 40 - Prompt.Length).ToArray());
        Check("cortado a mitad del prompt: conserva el workflow", m?.Workflow == Workflow && m.Prompt is null);

        foreach (var largo in new uint[] { ComfyStreams_Max + 1u, uint.MaxValue, 1_000_000u })
        {
            m = Leer(new PngBuilder().Text("prompt", Prompt).RawHeader("tEXt", largo).ToArray());
            Check($"largo corrupto {largo} termina el recorrido sin reservar", m?.Prompt == Prompt && m.Workflow is null);
        }

        m = Leer(new PngBuilder().Chunk("zTXt", [.. "workflow"u8.ToArray(), 0, 0, 1, 2, 3, 4]).Text("prompt", Prompt).ImageData().End().ToArray());
        Check("un zlib roto se ignora", m?.Workflow is null && m?.Prompt == Prompt);

        var bytes = new PngBuilder().Chunk("tIME", new byte[7]).Text("workflow", Workflow).ImageData().End().ToArray();
        Check("se lee desde un stream SIN seek", ComfyMetadataReader.Read(new ForwardOnlyStream(bytes))?.Workflow == Workflow);
    }

    /// <summary>El tope del lector (ComfyStreams.MaxBlockLength es interno): 64 MiB.</summary>
    private const uint ComfyStreams_Max = 64 * 1024 * 1024;

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    // ════════════════════════════════ MP4 / MOV ════════════════════════════════

    private static void Mp4Casos()
    {
        Console.WriteLine();
        Console.WriteLine("=== 2. MP4 / MOV: moov/udta/meta mdta, comentarios, cajas de 64 bits ===");

        var moov = Mp4.Movie(Mp4.UserData(Mp4.MdtaMeta(("workflow", Workflow), ("prompt", Prompt), ("encoder", "Lavf"))));
        var mdat = Mp4.Box("mdat", new byte[4096]);
        Check("claves mdta, moov antes de los datos", Ambos(Leer(Mp4.File(moov, mdat))));
        Check("claves mdta, moov DESPUES de los datos", Ambos(Leer(Mp4.File(mdat, moov))));

        var grande = Mp4.LargeBox("mdat", new byte[2048]);
        var moovGrande = Mp4.LargeBox("moov", Mp4.Box("mvhd", new byte[100]), Mp4.UserData(Mp4.MdtaMeta(("prompt", Prompt), ("workflow", Workflow))));
        var ultimo = Mp4.Box("mdat", new byte[64]);
        BinaryPrimitives.WriteUInt32BigEndian(ultimo, 0); // tamaño 0: hasta el final del archivo
        Check("cajas de 64 bits y mdat hasta el final", Ambos(Leer(Mp4.File(grande, moovGrande, ultimo))));

        var m = Leer(Mp4.File(Mp4.Movie(Mp4.UserData(Mp4.MdtaMeta(("Workflow", "not json"), ("WORKFLOW", Workflow), ("workflow", """{"stale":true}"""))))));
        Check("claves sin importar caja, gana el primer valor valido", m?.Workflow == Workflow && m.Prompt is null);

        Check("meta QuickTime sin version y flags", Ambos(Leer(Mp4.File(Mp4.Movie(Mp4.MdtaMeta(false, ("workflow", Workflow), ("prompt", Prompt)))))));

        var comentario = $$"""{"prompt":{{Prompt}},"workflow":{{Workflow}}}""";
        var ilst = Mp4.Box("ilst", Mp4.Box(Mp4.CommentType, Mp4.Data(comentario)));
        var meta = Mp4.Box("meta", [0, 0, 0, 0], Mp4.Box("hdlr", new byte[25]), ilst);
        m = Leer(Mp4.File(Mp4.Movie(Mp4.UserData(meta))));
        Check("item ©cmt con los grafos como objetos (VideoHelperSuite)",
            m?.Prompt == Prompt && m?.Workflow is { } w && JsonSerializer.Serialize(JsonDocument.Parse(w)) == JsonSerializer.Serialize(JsonDocument.Parse(Workflow)));

        var texto = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { prompt = Prompt, workflow = Workflow }));
        var clasico = new byte[4 + texto.Length];
        BinaryPrimitives.WriteUInt16BigEndian(clasico, (ushort)texto.Length);
        texto.CopyTo(clasico, 4);
        Check("comentario QuickTime clasico con los grafos como strings", Ambos(Leer(Mp4.File(Mp4.Movie(Mp4.UserData(Mp4.Box(Mp4.CommentType, clasico)))))));

        Check("sin tags de ComfyUI no hay grafo",
            Leer(Mp4.File(Mp4.Movie(Mp4.Box("mvhd", new byte[100]), Mp4.UserData(Mp4.MdtaMeta(("encoder", "Lavf61.7.100"), ("comment", "just a comment")))), Mp4.Box("mdat", new byte[512]))) is null &&
            Leer(Mp4.File(Mp4.Movie(Mp4.Box("mvhd", new byte[100])), Mp4.Box("mdat", new byte[512]))) is null);

        var cortada = Mp4.LargeBox("moov", Mp4.UserData(Mp4.MdtaMeta(("workflow", Workflow), ("prompt", Prompt))));
        BinaryPrimitives.WriteUInt64BigEndian(cortada.AsSpan(8), 4UL << 30);
        Check("un moov que dice 4 GiB en un archivo chico se lee hasta el final", Ambos(Leer(Mp4.File(cortada))));
    }

    // ════════════════════════════════ MATROSKA / WEBM ════════════════════════════════

    private static void MatroskaCasos()
    {
        Console.WriteLine();
        Console.WriteLine("=== 3. MATROSKA / WEBM: SimpleTags, COMMENT, SeekHead tras cluster de tamaño desconocido ===");

        var tags = Ebml.Tags(("workflow", Workflow), ("PROMPT", Prompt));
        Check("SimpleTags dan los dos grafos", Ambos(Leer(Ebml.File(Ebml.Element(0x1549A966, new byte[16]), Ebml.Cluster(4096), tags))));

        var comentario = JsonSerializer.Serialize(new { prompt = Prompt, workflow = JsonDocument.Parse(Workflow).RootElement });
        var m = Leer(Ebml.File(Ebml.Tags(("COMMENT", comentario))));
        Check("un COMMENT con los grafos", m?.Prompt == Prompt && m?.Workflow?.Contains("KSampler") == true);

        var tags2 = Ebml.Tags(("workflow", Workflow), ("prompt", Prompt));
        var cluster = Ebml.Concat(Ebml.Id(0x1F43B675), Ebml.UnknownSize, new byte[300]);
        var tamSeek = Ebml.SeekHead(0).Length;
        Check("tags despues de un cluster de tamaño desconocido, via SeekHead",
            Ambos(Leer(Ebml.File(Ebml.SeekHead(tamSeek + cluster.Length), cluster, tags2))));

        Check("sin tags de ComfyUI no hay grafo", Leer(Ebml.File(Ebml.Cluster(256), Ebml.Tags(("ENCODER", "Lavf")))) is null);
    }

    // ════════════════════════════════ WEBP / JPEG ════════════════════════════════

    private static void ExifCasos()
    {
        Console.WriteLine();
        Console.WriteLine("=== 4. WEBP / JPEG: textos EXIF \"workflow:{json}\" en los dos ordenes de bytes ===");

        foreach (var (little, header) in new[] { (true, true), (false, false), (true, false) })
        {
            var tiff = Exif.Tiff(little, (0x010F, $"workflow:{Workflow}"), (0x0110, $"prompt:{Prompt}"));
            Check($"WebP EXIF ({(little ? "II" : "MM")}, {(header ? "con" : "sin")} \"Exif\\0\\0\")",
                Ambos(Leer(Exif.Webp(header ? [.. "Exif\0\0"u8, .. tiff] : tiff))));
        }

        foreach (var little in new[] { true, false })
        {
            var tiff = Exif.Tiff(little, (0x010E, "a description"), (0x010F, $"Workflow:{Workflow}"), (0x0110, $"prompt:{Prompt}"));
            Check($"JPEG EXIF ({(little ? "II" : "MM")})", Ambos(Leer(Exif.Jpeg(tiff))));
        }

        var basura = Exif.Tiff(true, (0x010F, "Canon"), (0x0110, "prompt:not json"));
        Check("textos EXIF que no son grafos se ignoran", Leer(Exif.Jpeg(basura)) is null && Leer(Exif.Webp(basura)) is null);
    }

    // ════════════════════════════════ DETECCION Y ROBUSTEZ ════════════════════════════════

    private static void DeteccionYRobustez()
    {
        Console.WriteLine();
        Console.WriteLine("=== 5. FORMATO POR CONTENIDO, ARCHIVOS CORTADOS Y CORRUPTOS NUNCA TIRAN ===");

        (byte[] Head, ComfyMediaFormat Esperado)[] casos =
        [
            ([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0], ComfyMediaFormat.Png),
            ([0xFF, 0xD8, 0xFF, 0xE0], ComfyMediaFormat.Jpeg),
            ([0x52, 0x49, 0x46, 0x46, 1, 0, 0, 0, 0x57, 0x45, 0x42, 0x50], ComfyMediaFormat.Webp),
            ([0x1A, 0x45, 0xDF, 0xA3, 0x9F], ComfyMediaFormat.Matroska),
            ([0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D], ComfyMediaFormat.IsoMedia),
            ([0, 0, 0, 0x08, 0x77, 0x69, 0x64, 0x65], ComfyMediaFormat.IsoMedia),
            ([0x52, 0x49, 0x46, 0x46, 1, 0, 0, 0, 0x41, 0x56, 0x49, 0x20], ComfyMediaFormat.Unknown),
            ([0x47, 0x49, 0x46, 0x38, 0x39, 0x61], ComfyMediaFormat.Unknown),
            ([], ComfyMediaFormat.Unknown),
        ];
        foreach (var (head, esperado) in casos)
            Check($"{BitConverter.ToString(head)} -> {esperado}", ComfyMetadataReader.Detect(head) == esperado);

        // El formato lo dicen los bytes, no la extension: un MP4 llamado .png y un PNG llamado .mp4.
        var dir = Path.Combine(Path.GetTempPath(), "comfyprobe-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        var mp4ComoPng = Path.Combine(dir, "real.png");
        File.WriteAllBytes(mp4ComoPng, Mp4.File(Mp4.Movie(Mp4.UserData(Mp4.MdtaMeta(("workflow", Workflow), ("prompt", Prompt))))));
        var pngComoMp4 = Path.Combine(dir, "real.mp4");
        File.WriteAllBytes(pngComoMp4, new PngBuilder().Text("workflow", Workflow).Text("prompt", Prompt).ImageData().End().ToArray());
        Check("un MP4 llamado .png se lee como MP4", Ambos(ComfyMetadataReader.Read(mp4ComoPng)));
        Check("un PNG llamado .mp4 se lee como PNG", Ambos(ComfyMetadataReader.Read(pngComoMp4)));
        Directory.Delete(dir, recursive: true);

        Check("GIF y vacio no tienen grafo", Leer("GIF89a and then some bytes"u8.ToArray()) is null && Leer([]) is null);

        foreach (var nombre in new[] { "mp4", "mp4-large", "mkv", "webp", "jpeg", "png" })
        {
            var bytes = Muestra(nombre);
            var completa = Leer(bytes) is not null;
            var tiro = false;
            try
            {
                for (var largo = 0; largo < bytes.Length; largo++) ComfyMetadataReader.Read(new MemoryStream(bytes, 0, largo));
                var random = new Random(1234);
                for (var vuelta = 0; vuelta < 500; vuelta++)
                {
                    var corrupto = (byte[])bytes.Clone();
                    for (var flips = random.Next(1, 6); flips > 0; flips--) corrupto[random.Next(corrupto.Length)] = (byte)random.Next(256);
                    ComfyMetadataReader.Read(new MemoryStream(corrupto));
                }
            }
            catch (Exception ex)
            {
                tiro = true;
                Console.WriteLine($"      {nombre}: {ex.GetType().Name}: {ex.Message}");
            }
            Check($"{nombre}: entero se lee; cortado en cada byte y 500 corrupciones NO tiran", completa && !tiro);
        }
    }

    private static byte[] Muestra(string nombre) => nombre switch
    {
        "mp4" => Mp4.File(Mp4.Movie(Mp4.UserData(Mp4.MdtaMeta(("workflow", Workflow), ("prompt", Prompt)))), Mp4.Box("mdat", new byte[32])),
        "mp4-large" => Mp4.File(Mp4.LargeBox("mdat", new byte[16]), Mp4.LargeBox("moov", Mp4.UserData(Mp4.MdtaMeta(("prompt", Prompt))))),
        "mkv" => Ebml.File(Ebml.SeekHead(40), Ebml.Cluster(32), Ebml.Tags(("workflow", Workflow), ("prompt", Prompt))),
        "webp" => Exif.Webp(Exif.Tiff(false, (0x010F, $"workflow:{Workflow}"), (0x0110, $"prompt:{Prompt}"))),
        "jpeg" => Exif.Jpeg(Exif.Tiff(true, (0x010F, $"workflow:{Workflow}"), (0x0110, $"prompt:{Prompt}"))),
        _ => new PngBuilder().Text("workflow", Workflow).ImageData().End().ToArray(),
    };

    // ════════════════════════════════ NaN / Infinity ════════════════════════════════

    private static void NaNEInfinity()
    {
        Console.WriteLine();
        Console.WriteLine("=== 6. NaN / Infinity PELADOS (json de Python) NO TIRAN EL GRAFO ===");

        const string conNaN = """{"3":{"class_type":"KSampler","inputs":{"cfg":NaN,"denoise":Infinity,"x":-Infinity,"seed":7,"text":"NaN y Infinity en un string"}}}""";
        Check("JsonDocument solo lo rechaza (por eso mediatagger lo perdia)", !EsJsonEstricto(conNaN));

        var saneado = ComfyJson.Sanitize(conNaN);
        Check("saneado parsea", EsJsonEstricto(saneado));
        using (var doc = JsonDocument.Parse(saneado))
        {
            var inputs = doc.RootElement.GetProperty("3").GetProperty("inputs");
            Check("los tokens pelados pasan a null",
                inputs.GetProperty("cfg").ValueKind == JsonValueKind.Null &&
                inputs.GetProperty("denoise").ValueKind == JsonValueKind.Null &&
                inputs.GetProperty("x").ValueKind == JsonValueKind.Null);
            Check("lo demas queda igual (y el texto dentro de strings no se toca)",
                inputs.GetProperty("seed").GetInt32() == 7 && inputs.GetProperty("text").GetString() == "NaN y Infinity en un string");
        }
        Check("un JSON sin esos tokens vuelve la MISMA instancia", ReferenceEquals(ComfyJson.Sanitize(Prompt), Prompt));
        Check("identificadores que solo EMPIEZAN asi no se tocan",
            ComfyJson.Sanitize("""{"a":NaNx}""") == """{"a":NaNx}""");
        Check("un string con comillas escapadas no confunde", ComfyJson.Sanitize("""{"a":"x\"NaN","b":NaN}""") == """{"a":"x\"NaN","b":null}""");

        var m = Leer(new PngBuilder().Text("prompt", conNaN).ImageData().End().ToArray());
        Check("un PNG con NaN en el prompt SE LEE", m?.Prompt is { } p && EsJsonEstricto(p) && p.Contains("KSampler"));
        m = Leer(Mp4.File(Mp4.Movie(Mp4.UserData(Mp4.MdtaMeta(("prompt", conNaN))))));
        Check("un MP4 con NaN en el prompt SE LEE", m?.Prompt is { } q && EsJsonEstricto(q));
    }

    private static bool EsJsonEstricto(string text)
    {
        try { using var _ = JsonDocument.Parse(text); return true; }
        catch (JsonException) { return false; }
    }

    // ════════════════════════════════ CACHE ════════════════════════════════

    private static void Cache()
    {
        Console.WriteLine();
        Console.WriteLine("=== 7. CACHE: UNA LECTURA POR VERSION DEL ARCHIVO, NUNCA TIRA ===");

        ComfyMetadataCache.Clear();
        var dir = Path.Combine(Path.GetTempPath(), "comfyprobe-cache-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "render.png");
        File.WriteAllBytes(path, new PngBuilder().Text("workflow", Workflow).ImageData().End().ToArray());

        var a = ComfyMetadataCache.ReadAsync(path).GetAwaiter().GetResult();
        var b = ComfyMetadataCache.ReadAsync(path.ToLowerInvariant()).GetAwaiter().GetResult();
        Check("se lee (fuera del hilo) y la segunda vez sale del cache (misma ruta, otra caja)",
            a?.Workflow == Workflow && ReferenceEquals(a, b) && ComfyMetadataCache.DiskReads == 1);

        File.WriteAllBytes(path, new PngBuilder().Text("workflow", Workflow).Text("prompt", Prompt).ImageData().End().ToArray());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var c = ComfyMetadataCache.ReadCached(path);
        Check("si el archivo cambia, se relee", c?.Prompt == Prompt && ComfyMetadataCache.DiskReads == 2);

        Check("un archivo que no existe: null, sin tirar", ComfyMetadataCache.ReadCached(Path.Combine(dir, "no.png")) is null);
        Check("una ruta invalida: null, sin tirar", ComfyMetadataCache.ReadCached("\0<>|") is null);

        Directory.Delete(dir, recursive: true);
        ComfyMetadataCache.Clear();
    }

    // ════════════════════════════════ CONSTRUCTORES ════════════════════════════════

    /// <summary>PNG sintetico chunk por chunk con CRC validos (portado de mediatagger: Support/PngBuilder).</summary>
    private sealed class PngBuilder
    {
        private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        private readonly MemoryStream _bytes = new();

        public PngBuilder()
        {
            _bytes.Write(Signature);
            var ihdr = new byte[13]; // 1x1, RGBA de 8 bits
            BinaryPrimitives.WriteUInt32BigEndian(ihdr, 1);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), 1);
            ihdr[8] = 8;
            ihdr[9] = 6;
            Chunk("IHDR", ihdr);
        }

        public PngBuilder Chunk(string type, byte[] data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
            var typeBytes = Encoding.ASCII.GetBytes(type);
            _bytes.Write(length);
            _bytes.Write(typeBytes);
            _bytes.Write(data);
            Span<byte> crc = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32([.. typeBytes, .. data]));
            _bytes.Write(crc);
            return this;
        }

        /// <summary>Un encabezado que anuncia <paramref name="length"/> bytes y despues nada (largo corrupto).</summary>
        public PngBuilder RawHeader(string type, uint length)
        {
            Span<byte> header = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, length);
            _bytes.Write(header);
            _bytes.Write(Encoding.ASCII.GetBytes(type));
            return this;
        }

        public PngBuilder Text(string key, string text) =>
            Chunk("tEXt", [.. Encoding.Latin1.GetBytes(key), 0, .. Encoding.Latin1.GetBytes(text)]);

        public PngBuilder CompressedText(string key, string text) =>
            Chunk("zTXt", [.. Encoding.Latin1.GetBytes(key), 0, 0, .. Deflate(Encoding.Latin1.GetBytes(text))]);

        public PngBuilder InternationalText(string key, string text, bool compressed, string language = "", string translatedKey = "")
        {
            var body = Encoding.UTF8.GetBytes(text);
            return Chunk("iTXt",
            [
                .. Encoding.Latin1.GetBytes(key), 0,
                (byte)(compressed ? 1 : 0), 0,
                .. Encoding.ASCII.GetBytes(language), 0,
                .. Encoding.UTF8.GetBytes(translatedKey), 0,
                .. compressed ? Deflate(body) : body,
            ]);
        }

        public PngBuilder ImageData() => Chunk("IDAT", Deflate([0, 0, 0, 0, 0]));

        public PngBuilder End() => Chunk("IEND", []);

        public byte[] ToArray() => _bytes.ToArray();

        private static byte[] Deflate(byte[] data)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(data);
            return output.ToArray();
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint Crc32(byte[] data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }
    }

    private static class Mp4
    {
        public const uint CommentType = 0xA9636D74;

        public static byte[] Box(string type, params byte[][] parts) => Box(BinaryPrimitives.ReadUInt32BigEndian(Encoding.Latin1.GetBytes(type)), parts);

        public static byte[] Box(uint type, params byte[][] parts)
        {
            var body = parts.SelectMany(part => part).ToArray();
            var box = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(4), type);
            body.CopyTo(box, 8);
            return box;
        }

        public static byte[] LargeBox(string type, params byte[][] parts)
        {
            var body = parts.SelectMany(part => part).ToArray();
            var box = new byte[16 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box, 1);
            Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
            BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(8), (ulong)box.Length);
            body.CopyTo(box, 16);
            return box;
        }

        public static byte[] File(params byte[][] boxes) =>
            [.. Box("ftyp", "isom"u8.ToArray(), new byte[4], "isomiso2mp41"u8.ToArray()), .. boxes.SelectMany(box => box)];

        public static byte[] Movie(params byte[][] children) => Box("moov", children);

        public static byte[] UserData(params byte[][] children) => Box("udta", children);

        public static byte[] Data(string text) => Box("data", [0, 0, 0, 1], [0, 0, 0, 0], Encoding.UTF8.GetBytes(text));

        public static byte[] MdtaMeta(params (string Key, string Value)[] entries) => MdtaMeta(true, entries);

        // meta { hdlr (mdta), keys, ilst } como lo escribe ffmpeg; QuickTime omite versión y flags.
        public static byte[] MdtaMeta(bool fullBox, params (string Key, string Value)[] entries)
        {
            var count = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(count, (uint)entries.Length);
            var keys = Box("keys", [[0, 0, 0, 0], count, .. entries.Select(entry => Key(entry.Key))]);
            var items = Box("ilst", [.. entries.Select((entry, index) => Box((uint)index + 1, Data(entry.Value)))]);
            var hdlr = Box("hdlr", new byte[8], "mdta"u8.ToArray(), new byte[13]);
            return fullBox ? Box("meta", [0, 0, 0, 0], hdlr, keys, items) : Box("meta", hdlr, keys, items);
        }

        private static byte[] Key(string name)
        {
            var text = Encoding.UTF8.GetBytes(name);
            var key = new byte[8 + text.Length];
            BinaryPrimitives.WriteUInt32BigEndian(key, (uint)key.Length);
            "mdta"u8.CopyTo(key.AsSpan(4));
            text.CopyTo(key, 8);
            return key;
        }
    }

    private static class Ebml
    {
        public static readonly byte[] UnknownSize = [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

        public static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(part => part)];

        public static byte[] Id(uint id)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, id);
            return [.. bytes.SkipWhile(b => b == 0)];
        }

        // Tamaños siempre en 8 bytes (legal, y deja las posiciones fáciles de calcular).
        public static byte[] Element(uint id, params byte[][] parts)
        {
            var body = Concat(parts);
            var size = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(size, (ulong)body.Length);
            size[0] = 0x01;
            return Concat(Id(id), size, body);
        }

        public static byte[] Uint(uint id, long value)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            return Element(id, bytes);
        }

        public static byte[] Text(uint id, string text) => Element(id, Encoding.UTF8.GetBytes(text));

        public static byte[] Cluster(int size) => Element(0x1F43B675, new byte[size]);

        public static byte[] Tags(params (string Name, string Value)[] tags) =>
            Element(0x1254C367, Element(0x7373, [Element(0x63C0), .. tags.Select(tag =>
                Element(0x67C8, Text(0x45A3, tag.Name), Text(0x4487, tag.Value)))]));

        public static byte[] SeekHead(long tagsPosition) =>
            Element(0x114D9B74, Element(0x4DBB, Element(0x53AB, Id(0x1254C367)), Uint(0x53AC, tagsPosition)));

        public static byte[] File(params byte[][] elements) =>
            Concat(Element(0x1A45DFA3, Text(0x4282, "webm")), Id(0x18538067), UnknownSize, Concat(elements));
    }

    private static class Exif
    {
        public static byte[] Tiff(bool littleEndian, params (ushort Tag, string Text)[] entries)
        {
            var dataStart = 8 + 2 + entries.Length * 12 + 4;
            var values = entries.Select(entry => Encoding.UTF8.GetBytes(entry.Text + "\0")).ToArray();
            var tiff = new byte[dataStart + values.Sum(value => value.Length)];
            void U16(int at, int v)
            {
                if (littleEndian) BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(at), (ushort)v);
                else BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at), (ushort)v);
            }

            void U32(int at, int v)
            {
                if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(at), (uint)v);
                else BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at), (uint)v);
            }

            tiff[0] = tiff[1] = (byte)(littleEndian ? 'I' : 'M');
            U16(2, 42);
            U32(4, 8);
            U16(8, entries.Length);
            var offset = dataStart;
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = 10 + i * 12;
                U16(entry, entries[i].Tag);
                U16(entry + 2, 2);
                U32(entry + 4, values[i].Length);
                U32(entry + 8, offset);
                values[i].CopyTo(tiff, offset);
                offset += values[i].Length;
            }
            return tiff;
        }

        public static byte[] Webp(byte[] exif)
        {
            var body = Ebml.Concat("WEBP"u8.ToArray(), Chunk("VP8X", new byte[10]), Chunk("VP8 ", new byte[13]), Chunk("EXIF", exif));
            return Ebml.Concat("RIFF"u8.ToArray(), BitConverter.GetBytes(body.Length), body);
        }

        private static byte[] Chunk(string fourCc, byte[] data) =>
            Ebml.Concat(Encoding.ASCII.GetBytes(fourCc), BitConverter.GetBytes(data.Length), data, data.Length % 2 == 1 ? [0] : []);

        public static byte[] Jpeg(byte[] tiff)
        {
            var app1 = Ebml.Concat("Exif\0\0"u8.ToArray(), tiff);
            return Ebml.Concat([0xFF, 0xD8], Segment(0xE0, "JFIF\0"u8.ToArray()), Segment(0xE1, app1),
                Segment(0xDB, new byte[65]), [0xFF, 0xDA, 0x00, 0x02, 0x12, 0x34], [0xFF, 0xD9]);
        }

        private static byte[] Segment(byte marker, byte[] data)
        {
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(data.Length + 2));
            return Ebml.Concat([0xFF, marker], length, data);
        }
    }
}
