using AmpzMediaBoard.Layout;

namespace AmpzMediaBoard.Board;

/// <summary>
/// Espacio = pausar / reanudar TODOS los clips a la vista (pestaña activa + panel fijado), juntos.
/// Decisión del usuario: con varios videos corriendo (y sobre todo con "correr todo una vez") lo
/// que se quiere es frenar el board entero para mirar, no un sector. El ▶ de cada sector sigue
/// siendo por sector.
///
/// Regla: si ALGUNO suena → se pausan todos; si ninguno → se reanudan todos. Un solo toggle que
/// siempre converge: con un board mezclado (uno pausado a mano, otros sonando) el primer Espacio
/// deja todo quieto y el segundo larga todo junto.
///
/// ⚠ Quién entra es EXACTAMENTE lo mismo que "correr todo una vez" (<see cref="RunOnce.Scope"/> +
/// <see cref="RunOnce.Targets"/>): video o audio con reproductor, no congelado. Imágenes, vacíos,
/// ausentes y tapados por una expansión quedan fuera — reanudar un tapado lo pondría a decodificar
/// detrás de la expansión, y al descongelar saldría fuera de sincronía.
/// ⚠ NO cancela la corrida de "correr todo una vez" (TogglePlay sí): ver SectorNode.PauseForAll.
/// </summary>
public static class PlayAll
{
    /// <summary>La regla, pura: ¿el Espacio pausa? (sí, si cualquiera de los objetivos suena).</summary>
    public static bool ShouldPause(IEnumerable<bool> playing) => playing.Any(p => p);

    /// <summary>
    /// El toggle sobre un alcance. Devuelve lo que hizo (true = pausó, false = reanudó, null = no
    /// había nadie) para el DiagLog y las sondas. Los dos bucles corren en ESTA vuelta del
    /// Dispatcher, sin nada caro en el medio: es lo que hace que reanuden juntos.
    /// </summary>
    public static bool? Toggle(IEnumerable<SectorNode> scope)
    {
        var targets = RunOnce.Targets(scope);
        if (targets.Count == 0) return null;

        var pause = ShouldPause(targets.Select(s => s.IsPlayingForAll));
        foreach (var sector in targets)
        {
            if (pause) sector.PauseForAll();
            else sector.ResumeForAll();
        }

        DiagLog.Write($"playall {(pause ? "pause" : "resume")} n={targets.Count}");
        return pause;
    }
}
