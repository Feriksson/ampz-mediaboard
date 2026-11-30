using System.Diagnostics;
using AmpzMediaBoard.Persistence;

namespace AmpzMediaBoard.Media;

/// <summary>
/// Saca la onda de un audio con el ffmpeg que viaja con la app. Lo impuro: el proceso, el pipe y el
/// caché. La regla (argumentos, reducción a picos, clave) vive en <see cref="WaveformMath"/>.
///
/// ⚠ El MISMO ffmpeg que el ping-pong (<see cref="PingPongRenderer.BundledFfmpeg"/>), nunca el del
/// PATH, por el mismo motivo. Sin ffmpeg la feature se apaga sola: la timeline queda lisa.
///
/// El caché es en MEMORIA y por proceso (no hay estado en disco: "arranque limpio"). Intercambiar,
/// fijar o re-vincular el mismo archivo no vuelve a decodificar.
/// </summary>
public static class WaveformExtractor
{
    public static bool IsAvailable => PingPongRenderer.IsAvailable;

    private static readonly Dictionary<string, float[]> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Dos decodificaciones a la vez como mucho. Es trabajo liviano (solo audio, 8 kHz), pero abrir
    /// un board con ocho audios lanzaría ocho ffmpeg peleándole el disco a los que reproducen.
    /// </summary>
    private static readonly SemaphoreSlim Slots = new(2, 2);

    /// <summary>
    /// Picos normalizados 0..1 de <paramref name="sourcePath"/>, del caché o decodificando. Corre
    /// ENTERO fuera del hilo de UI (Task.Run + ConfigureAwait(false)): quien lo espera con await
    /// desde la UI vuelve a la UI recién con el resultado. Cancelar MATA ffmpeg y tira
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public static Task<float[]> GetOrCreateAsync(string sourcePath, CancellationToken ct, string? ffmpegPath = null) =>
        Task.Run(async () =>
        {
            var key = WaveformMath.CacheKey(Path.GetFullPath(sourcePath), File.GetLastWriteTimeUtc(sourcePath));
            lock (Cache) if (Cache.TryGetValue(key, out var hit)) return hit;

            await Slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Mientras esperábamos turno, otro sector pudo haber pedido el MISMO archivo.
                lock (Cache) if (Cache.TryGetValue(key, out var late)) return late;

                var peaks = await DecodeAsync(ffmpegPath ?? PingPongRenderer.BundledFfmpeg, sourcePath, ct).ConfigureAwait(false);
                lock (Cache) Cache[key] = peaks;
                return peaks;
            }
            finally
            {
                Slots.Release();
            }
        }, ct);

    private static async Task<float[]> DecodeAsync(string ffmpeg, string sourcePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            // Oculto: sin esto aparece una consola negra encima del board.
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in WaveformMath.BuildArguments(sourcePath)) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };

        // stderr se drena ASINCRÓNICO (con el pipe lleno ffmpeg se bloquea) y se guarda la cola
        // para el log si falla.
        var tail = new Queue<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (tail)
            {
                tail.Enqueue(e.Data);
                if (tail.Count > 12) tail.Dequeue();
            }
        };

        process.Start();
        process.BeginErrorReadLine();
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* ya terminó */ }

        var acc = new WaveformMath.Accumulator();

        // Cancelar = MATAR: al morir ffmpeg se cierra el pipe y la lectura de abajo termina sola.
        using (ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* ya terminó */ } }))
        {
            // ⚠ stdout se lee como STREAM binario, a pedazos: nunca un ReadToEnd a string (una hora
            // de PCM son 57 MB, y además no es texto). Cada pedazo se reduce al momento.
            var stream = process.StandardOutput.BaseStream;
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
                acc.Add(buffer.AsSpan(0, read));

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0 || acc.Samples == 0)
        {
            string detail;
            lock (tail) detail = string.Join(Environment.NewLine, tail);
            throw new InvalidOperationException(
                $"ffmpeg salió con código {process.ExitCode} y {acc.Samples} muestras.{Environment.NewLine}{detail}");
        }

        return acc.Finish();
    }

    /// <summary>
    /// Deja asentado por qué no hubo onda (crash log + DiagLog), como el ping-pong. NUNCA voltea la
    /// app ni molesta: la timeline queda lisa y el audio suena igual.
    /// </summary>
    public static void LogFailure(string sourcePath, Exception ex)
    {
        DiagLog.Write($"waveform error {sourcePath}: {ex.Message.Replace(Environment.NewLine, " | ")}");
        try
        {
            File.AppendAllText(AppPaths.CrashLog,
                $"""

                ===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [waveform] =====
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
