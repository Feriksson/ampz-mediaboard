using System.Globalization;
using System.Windows.Media.Imaging;
using AmpzMediaBoard.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using LibVLCSharp.Shared;

namespace AmpzMediaBoard.Layout;

/// <summary>
/// HOJA del árbol de layout: un sector de la pantalla. Es a la vez el nodo de layout y el
/// ViewModel del media que contiene — decisión deliberada de NO partirlo en dos objetos
/// espejados que habría que mantener sincronizados a mano por cero beneficio real.
///
/// Un sector vacío es un sector válido: el board arranca con uno solo, vacío.
/// </summary>
public sealed partial class SectorNode : LayoutNode, IDisposable
{
    /// <summary>
    /// Margen de seguridad del loop, en ms. El polling corre cada ~30ms, así que si esperáramos
    /// a que Time supere EXACTO el marker B nos pasaríamos de largo hasta 30ms. Disparamos un
    /// poco antes para que el corte se sienta en el punto marcado.
    /// </summary>
    private const double LoopGuardMs = 40;

    /// <summary>
    /// Enfriamiento entre saltos de loop. Sin esto, una zona de loop más corta que la latencia
    /// del seek de VLC entra en un bucle de saltos y el video queda congelado tartamudeando.
    /// </summary>
    private const long ReseekCooldownMs = 150;

    /// <summary>
    /// Enfriamiento tras RELANZAR el clip (final de loop). Es más largo que el del seek porque
    /// acá VLC tiene que volver a ABRIR el archivo: durante ese rato `Time` devuelve 0 y, sin un
    /// margen más generoso, el caso "estoy antes del marker A" leería ese 0 como que el salto no
    /// funcionó y relanzaría de nuevo — el clip nunca terminaría de abrir.
    /// </summary>
    private const long RelaunchCooldownMs = 500;

    /// <summary>
    /// Cuánto ANTES del final real del clip se cierra la zona de loop, en ms.
    ///
    /// Esto es lo que mata el INTERVALO NEGRO entre repetición y repetición, y el porqué está
    /// en la diferencia de precio entre los dos caminos que tiene EnforceLoop para volver al
    /// marker A:
    ///
    /// | Camino | Cuándo | Qué hace VLC | Costo |
    /// |---|---|---|---|
    /// | <c>SeekTo</c>      | el playhead cruza B a mitad de clip | mueve el input, que sigue ABIERTO | hipito de decenas de ms, la imagen NO se va |
    /// | <c>RestartFrom</c> | el clip llegó a Ended                | <c>Stop()</c> + Media NUEVO + <c>Play()</c>: reabre el archivo, re-inicializa demuxer y codec y vuelve a llenar el caché | **cientos de ms EN NEGRO** |
    ///
    /// Con la zona por defecto (B = duración) el loop caía SIEMPRE en la fila de abajo: el
    /// playhead nunca alcanzaba a "cruzar" B porque VLC cortaba el stream primero. O sea que el
    /// caso más común de la app —soltar un clip y que loopee entero— era justo el que pagaba el
    /// reinicio caro. Con varios sectores es peor todavía: si los clips duran parecido se
    /// sincronizan y reabren todos a la vez, peleándose el disco.
    ///
    /// El arreglo es que el playhead cruce B ANTES de que VLC llegue a Ended: la zona efectiva
    /// se cierra este margen antes del final real. El loop pasa a ser un seek y el negro
    /// desaparece. El precio es perder los últimos ~150ms del clip; en un board de referencia no
    /// se percibe, y es un intercambio infinitamente mejor que medio segundo de pantalla negra.
    ///
    /// ⚠ El margen NO es arbitrario: el latido es de 33ms, así que 150ms son ~4 ticks de aire.
    /// Hace falta ese colchón porque bajo carga (seis clips decodificando) la cola del Dispatcher
    /// se atrasa, y con un margen de un solo tick el clip termina igual y volvés al reinicio caro.
    ///
    /// ⚠ <c>RestartFrom</c> NO se elimina: sigue siendo la red por si un tick se pierde del todo
    /// y el clip llega al final igual. Es el camino excepcional ahora, no el normal.
    /// </summary>
    private const double TailGuardMs = 150;

    /// <summary>
    /// Techo de la EXTRAPOLACIÓN del playhead, en ms. Ver <see cref="Tick"/>.
    ///
    /// ⚠ <c>player.Time</c> NO avanza continuo: VLC lo actualiza a SALTOS. Medido con
    /// <c>tools/RestartProbe</c> sobre un clip de 4s a 25fps, el valor se queda quieto ~10 ticks
    /// y después salta ~324ms de una. O sea que la resolución real de la posición es un orden de
    /// magnitud PEOR que nuestro latido de 33ms, y eso rompía dos cosas a la vez: el playhead de
    /// la timeline se movía a los tirones, y el corte del loop se volvía una lotería (si el
    /// último salto caía justo por debajo del marker B, el clip llegaba al final igual).
    ///
    /// Entre salto y salto la posición se estima con el RELOJ DE PARED, que es exactamente lo
    /// que hace la barra de progreso de cualquier reproductor.
    ///
    /// El techo existe para que un CUELGUE de VLC (buffering, disco lento) no dispare una
    /// posición inventada que corra sola para siempre: si pasó más que esto sin una lectura
    /// nueva, se deja de estimar y se muestra el último valor real.
    /// </summary>
    private const long MaxExtrapolationMs = 600;

    /// <summary>Última posición REAL leída de VLC, y el instante en que la vimos cambiar.</summary>
    private long _lastRealTimeMs = -1;

    private long _lastRealTimeTick;

    private long _lastSeekTick;

    /// <summary>
    /// El sector está CONGELADO: su superficie de video está oculta y el clip pausado mientras
    /// el usuario arrastra un splitter. Ver <see cref="Freeze"/>.
    /// </summary>
    public bool IsFrozen { get; private set; }

    /// <summary>Si el clip estaba reproduciendo cuando se congeló, hay que devolverlo a Play al descongelar.</summary>
    private bool _resumeAfterThaw;

    /// <summary>Cuánto dura el enfriamiento en curso. Lo fija quien haya movido el playhead.</summary>
    private long _seekCooldownMs = ReseekCooldownMs;

    /// <summary>
    /// El media abierto pero TODAVÍA NO reproducido. Ver <see cref="StartPending"/>: la
    /// reproducción se arranca recién cuando la vista enganchó el reproductor a su superficie.
    /// </summary>
    private LibVLCSharp.Shared.Media? _pending;

    [ObservableProperty] private string? _mediaPath;
    [ObservableProperty] private MediaKind _kind = MediaKind.None;
    [ObservableProperty] private string _title = "Sector vacío";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isSelected;

    /// <summary>Duración total del clip en ms. 0 hasta que VLC termina de abrir el archivo.</summary>
    [ObservableProperty] private double _durationMs;

    /// <summary>Posición actual del playhead en ms. La refresca el tick del board.</summary>
    [ObservableProperty] private double _positionMs;

    [ObservableProperty] private double _loopStartMs;
    [ObservableProperty] private double _loopEndMs;

    /// <summary>Si está en false, el clip corre de punta a punta ignorando los markers.</summary>
    [ObservableProperty] private bool _loopEnabled = true;

    /// <summary>El MediaPlayer de VLC. Uno por sector con video o audio; null si el sector está vacío o tiene imagen.</summary>
    [ObservableProperty] private MediaPlayer? _player;

    /// <summary>Fuente para los sectores de imagen. null si el sector no es una imagen.</summary>
    [ObservableProperty] private BitmapImage? _imageSource;

    /// <summary>
    /// Path de un archivo que el board recuerda pero que YA NO ESTÁ en el disco.
    ///
    /// Esto NO es un detalle cosmético: sin este campo, un clip movido o borrado dejaba el sector
    /// vacío y el path se perdía. Como el board se autoguarda al cerrar, bastaba abrir la app UNA
    /// vez con el archivo ausente para borrar para siempre la referencia Y los markers de loop
    /// que te había costado ajustar. El board se degradaba solo, en silencio.
    /// Ahora la referencia SOBREVIVE: el sector muestra qué falta y te deja re-vincularlo.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMissing))]
    private string? _missingPath;

    public bool IsMissing => MissingPath is not null;

    public bool HasMedia => Kind != MediaKind.None;

    #region Ping-pong (loop ida y vuelta) — estado

    /// <summary>
    /// Espera tras el ÚLTIMO movimiento de un marker antes de regenerar el archivo ida y vuelta.
    /// Un arrastre de marker dispara decenas de cambios por segundo; generar en cada uno sería
    /// lanzar y matar ffmpeg en ráfaga. 600 ms: lo que tarda en notarse que "ya lo soltaste".
    /// </summary>
    private const int PingPongDebounceMs = 600;

    /// <summary>
    /// El usuario PIDIÓ el loop ida y vuelta. Es la INTENCIÓN (se persiste en el .mboard y viaja
    /// en <see cref="MediaSnapshot"/>), no lo que está sonando: eso lo dice
    /// <see cref="PingPongStatus"/>. Separarlos es lo que permite, por ejemplo, abrir un board
    /// con ping-pong en una máquina SIN ffmpeg sin degradarlo: el pedido sobrevive, el estado
    /// dice "no disponible", y al guardar no se pierde nada (misma lógica que el archivo ausente).
    /// </summary>
    [ObservableProperty] private bool _pingPong;

    [ObservableProperty] private PingPongStatus _pingPongStatus;

    /// <summary>Detalle del último error de ffmpeg, para el tooltip del estado.</summary>
    [ObservableProperty] private string? _pingPongError;

    /// <summary>
    /// VLC está reproduciendo el archivo GENERADO (no el original). Mientras sea true el sector
    /// está mudo: el generado no tiene pista de audio. Lo mira la vista para explicar por qué el
    /// silencio y el volumen no hacen nada — sin tocar <see cref="IsMuted"/> ni <see cref="Volume"/>.
    /// </summary>
    [ObservableProperty] private bool _playsPingPongFile;

    /// <summary>
    /// Lo que VLC reproduce en realidad: el archivo ida y vuelta, o null = el original
    /// (<see cref="MediaPath"/>). ⚠ <see cref="MediaPath"/> SIEMPRE es el original: persistencia,
    /// copiar el path, archivo ausente, intercambio y fijar trabajan con él y ni se enteran de
    /// que existe un generado. Esto es SOLO "qué abre VLC".
    /// </summary>
    private string? _playbackPath;

    /// <summary>La clave de caché del generado cargado (ver PingPongMath.CacheKey).</summary>
    private string? _ppKey;

    /// <summary>
    /// La zona (en tiempo ORIGINAL) con la que se generó el archivo CARGADO. Se guarda aparte de
    /// los markers a propósito: mientras el usuario mueve un marker, el archivo viejo sigue
    /// sonando hasta que el nuevo está listo, y su tiempo solo se puede traducir con la zona
    /// con la que fue hecho. Traducirlo con los markers VIVOS pondría el playhead en cualquier lado.
    /// </summary>
    private double _ppStartMs;

    private double _ppEndMs;

    /// <summary>Largo del archivo generado según VLC. 0 hasta que abre. Ver <see cref="PlayLengthMs"/>.</summary>
    private double _ppLengthMs;

    /// <summary>
    /// Posición en el tiempo del ARCHIVO QUE REPRODUCE VLC. Es lo que el loop compara y a donde
    /// salta. En modo normal coincide con <see cref="PositionMs"/>; en ping-pong NO: ahí
    /// PositionMs es el tiempo ORIGINAL (lo que ve el usuario) y esto el del generado. Tenerlos
    /// separados es lo que garantiza que nada reinterprete un tiempo como el otro.
    /// </summary>
    private double _playMs;

    private CancellationTokenSource? _ppCts;

    private int _ppDiagTicks;

    /// <summary>Duración del archivo que reproduce VLC (el original o el generado).</summary>
    private double PlayLengthMs => _playbackPath is null ? DurationMs : _ppLengthMs;

    #endregion

    /// <summary>
    /// Volumen del sector, 0..100. Es POR SECTOR y no global: en un board con varios clips
    /// corriendo, lo normal es querer escuchar uno solo y tener el resto de fondo o en silencio.
    /// </summary>
    [ObservableProperty] private int _volume = 100;

    /// <summary>
    /// Silencio del sector. Va aparte del volumen a propósito: mutear y volver NO te hace
    /// perder el nivel que habías ajustado, que es lo que pasaría si mutear fuera "volumen a 0".
    /// </summary>
    [ObservableProperty] private bool _isMuted;

    /// <summary>
    /// Efecto de entrada de la FOTO (✨ en la cabecera, solo imágenes). Es dato del clip, como el
    /// ping-pong: se persiste (solo si ≠ None), viaja en <see cref="MediaSnapshot"/> y
    /// <see cref="Unload"/> lo resetea — una imagen nueva arranca sin efecto; quien quiere
    /// conservarlo (Relink, Restore) lo vuelve a poner después. Cambiarlo es un cambio sin
    /// guardar (lo ve la comparación contra el archivo). La animación es de SectorView.
    /// </summary>
    [ObservableProperty] private PhotoEffect _photoEffect;

    /// <summary>
    /// Nota libre del sector ("rs256 + gppfan"): para qué es ESTE clip, a simple vista, al
    /// comparar resultados lado a lado. Dato del clip, como el efecto de foto: viaja en
    /// <see cref="MediaSnapshot"/> (intercambiar, fijar/desfijar), <see cref="Unload"/> la borra
    /// (un clip nuevo no hereda la nota del anterior) y Relink/Remount/Restore la conservan.
    /// Siempre NORMALIZADA (<see cref="NormalizeNote"/>): null o texto sin espacios de borde, una
    /// línea. Se persiste solo si hay texto; editarla es un cambio sin guardar (lo ve la
    /// comparación contra el archivo, no un flag). La tira donde se ve y edita es de SectorView.
    /// </summary>
    [ObservableProperty] private string? _note;

    /// <summary>
    /// La nota tal como se guarda y se compara: una línea (los saltos pegados pasan a espacio),
    /// sin espacios de borde, y null si no queda nada. ⚠ La MISMA función al editar, al escribir
    /// el .mboard y al normalizar lo leído: si divergieran, un "Note": " x " tocado a mano se
    /// leería siempre como modificado.
    /// </summary>
    public static string? NormalizeNote(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var oneLine = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return oneLine.Length == 0 ? null : oneLine;
    }

    /// <summary>Pone la nota normalizada. Lo usa la tira de la vista al confirmar la edición.</summary>
    public void SetNote(string? text) => Note = HasMedia || IsMissing ? NormalizeNote(text) : null;

    #region Zoom con la rueda (runtime)

    // ⚠ Los dos zooms son de TIEMPO DE EJECUCIÓN, como la expansión: NO se persisten, NO viajan en
    // MediaSnapshot (intercambiar o fijar arrancan en 1×) y NO son un cambio sin guardar (el
    // .mboard no los escribe, así que MatchesFile ni se entera). Viven en el nodo y no en la vista
    // porque la vista se reconstruye entera al partir/cerrar (BoardView.Rebuild): un zoom en la
    // vista se perdería por partir OTRO sector. Unload los resetea (clip nuevo = 1×); Remount los
    // conserva, igual que los markers.

    /// <summary>Zoom del track, 1×..64× (lo sanea TimelineZoom contra la duración). Lo escribe LoopTimeline (TwoWay).</summary>
    [ObservableProperty] private double _trackZoom = 1;

    /// <summary>Inicio de la ventana visible del track, en ms del ORIGINAL (misma escala que PositionMs).</summary>
    [ObservableProperty] private double _trackViewStartMs;

    /// <summary>Zoom de la imagen (foto o video), 1×..8×. La vista lo aplica (transform de WPF o crop de VLC).</summary>
    [ObservableProperty] private double _imageZoom = 1;

    /// <summary>Centro de lo que se ve, normalizado 0..1 sobre la imagen (no píxeles). Ver Controls/ImageZoom.</summary>
    [ObservableProperty] private double _imageCenterX = 0.5;

    [ObservableProperty] private double _imageCenterY = 0.5;

    public void ResetTrackZoom()
    {
        TrackZoom = 1;
        TrackViewStartMs = 0;
    }

    public void ResetImageZoom()
    {
        ImageZoom = 1;
        ImageCenterX = 0.5;
        ImageCenterY = 0.5;
    }

    /// <summary>Tecla 0: los dos zooms del sector a 1×.</summary>
    public void ResetZoom()
    {
        ResetTrackZoom();
        ResetImageZoom();
    }

    #endregion

    partial void OnVolumeChanged(int value) => ApplyAudio();

    partial void OnIsMutedChanged(bool value) => ApplyAudio();

    private int _boardMasterVolume = 100;

    /// <summary>
    /// Volumen general del BOARD al que pertenece este sector, 0..100. NO es del sector: lo
    /// EMPUJA <c>BoardViewModel</c> (al cambiar el master, al partir, al reemplazar el árbol).
    ///
    /// ¿Por qué empujado y no un callback al board? Porque el nodo existe SIN board: BoardStore
    /// arma el árbol entero (y hasta carga los clips) antes de que ningún BoardViewModel lo
    /// adopte, y las sondas lo usan suelto. Un callback obligaría a un "board nulo" en cada una
    /// de esas rutas; un valor empujado arranca en 100 (neutro) y el nodo sigue siendo
    /// autosuficiente. Además deja la dependencia en un solo sentido: board → nodo.
    ///
    /// ⚠ NO viaja en <see cref="MediaSnapshot"/> ni se persiste por sector: es del board. Al
    /// intercambiar clips entre sectores, cada nodo conserva el master de SU board.
    /// </summary>
    public int BoardMasterVolume
    {
        get => _boardMasterVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (_boardMasterVolume == clamped) return;
            _boardMasterVolume = clamped;
            ApplyAudio();
        }
    }

    /// <summary>
    /// Volumen que recibe VLC: el del sector ESCALADO por el master del board.
    ///
    /// Escala y no pisa (decisión del usuario): bajar el master a la mitad baja TODO a la mitad
    /// y conserva la MEZCLA — el sector que tenías a 80 contra otro a 20 sigue sonando 4 veces
    /// más fuerte. Pisar los volúmenes con el master borraría ese balance que te costó armar.
    /// Función pura y estática para poder probarla sin VLC (tools/BoardProbe).
    /// </summary>
    public static int EffectiveVolume(int sectorVolume, int masterVolume) =>
        (int)Math.Round(
            Math.Clamp(sectorVolume, 0, 100) * Math.Clamp(masterVolume, 0, 100) / 100.0,
            MidpointRounding.AwayFromZero);

    /// <summary>
    /// ¿Este sector tiene (o tendría) audio? Video o audio cargado, o uno AUSENTE: su silencio se
    /// persiste y viaja con el clip, así que el "solo" también lo tiene que alcanzar — al
    /// re-vincularlo tiene que volver callado, como el resto del board.
    /// Imágenes y sectores vacíos no suenan: tocarles el mute sería cambiar un estado invisible.
    /// </summary>
    public bool HasAudio =>
        MediaKinds.IsPlayable(Kind) ||
        (MissingPath is { } missing && MediaKinds.IsPlayable(MediaKinds.FromPath(missing)));

    /// <summary>
    /// Empuja volumen y mute al reproductor.
    ///
    /// ⚠ VLC no acepta el volumen hasta que la salida de audio existe, y esa salida se crea
    /// recién cuando el input abrió. Por eso esto se llama en TRES momentos: al cambiar la
    /// propiedad, al arrancar la reproducción, y en el tick donde la duración se conoce por
    /// primera vez (que es la señal de que el media ya abrió de verdad). Llamarlo una sola vez
    /// al cargar deja el nivel sin aplicar y el sector suena siempre a 100.
    /// (Cambiar el master del board es una cuarta entrada, pero es la misma que "cambió la
    /// propiedad": ver <see cref="BoardMasterVolume"/>.)
    /// </summary>
    private void ApplyAudio()
    {
        if (Player is null) return;
        var effective = EffectiveVolume(Volume, BoardMasterVolume);
        Player.Volume = effective;
        Player.Mute = IsMuted;

        // Para las pruebas: lo que PEDIMOS y lo que VLC dice tener. Antes de que exista la salida
        // de audio VLC devuelve -1, y es justo lo que demuestra por qué hacen falta los tres
        // momentos. Apagado salvo con AMPZ_DIAG_LOG.
        if (DiagLog.Enabled)
            DiagLog.Write($"audio {Title} sector={Volume} master={BoardMasterVolume} req={effective} vlc={Player.Volume} mute={IsMuted} vlcmute={Player.Mute}");
    }

    /// <summary>
    /// Para las pruebas: lo que VLC dice tener AHORA, SIN escribir nada antes. Es lo que
    /// distingue "cada player tiene su volumen" de "todos comparten uno": la línea <c>audio</c>
    /// de <see cref="ApplyAudio"/> lee justo después de escribir, así que con un control
    /// compartido igual devolvería lo recién puesto. Este readback se toma DESPUÉS de que
    /// todos los sectores aplicaron el suyo — si el control es compartido, todos leen el del
    /// último. Ver tools/test-audio.ps1. Solo con AMPZ_DIAG_LOG.
    /// </summary>
    public void DiagAudioState()
    {
        if (!DiagLog.Enabled || Player is null || !IsPlaying) return;
        DiagLog.Write($"audiostate {Title} req={EffectiveVolume(Volume, BoardMasterVolume)} vlc={Player.Volume} mute={IsMuted} vlcmute={Player.Mute}");
    }

    private static double _globalRate = PlaybackSpeed.Normal;

    /// <summary>
    /// Velocidad de reproducción GLOBAL de la app (decisión del usuario: una sola para todos los
    /// clips; las pestañas de fondo están suspendidas igual). Estática y SIN evento a propósito:
    /// un evento estático retendría cada nodo para siempre. Quien la cambia (MainWindow) la escribe
    /// acá y después llama <see cref="ApplyRate"/> en cada sector de cada pestaña y del panel; los
    /// players NUEVOS la leen solos al arrancar.
    /// ⚠ De tiempo de ejecución: NO se persiste, NO viaja en MediaSnapshot, NO es cambio sin guardar.
    /// </summary>
    public static double GlobalRate
    {
        get => _globalRate;
        set => _globalRate = PlaybackSpeed.Clamp(value);
    }

    /// <summary>
    /// Empuja la velocidad global al reproductor. Mismo patrón que <see cref="ApplyAudio"/>: un
    /// MediaPlayer NUEVO arranca a 1×, y hay players nuevos por todos lados (Load/Remount,
    /// SwitchPlayback del ping-pong). Por eso se aplica al crear el player, al arrancar
    /// (StartPending, RestartFrom), en el tick donde abre el media y al descongelar: si VLC
    /// ignorara alguno de esos momentos, el siguiente la vuelve a poner. El audio (♫) también la
    /// toma: VLC estira el sonido sin cambiar el tono.
    /// Medido (tools/RestartProbe caso 5, libvlc 3.0.23): fijada SOLO antes del Play, en el player
    /// recién creado, VLC ya la respeta — los demás momentos son red, no la fuente.
    /// </summary>
    public void ApplyRate()
    {
        if (Player is null) return;
        Player.SetRate((float)GlobalRate);
        if (DiagLog.Enabled) DiagLog.Write($"rate {Title} req={GlobalRate} vlc={Player.Rate} state={Player.State}");
    }

    /// <summary>
    /// Carga un archivo en el sector, reemplazando lo que hubiera.
    /// <paramref name="startAtMs"/> arranca el clip desde ese punto (lo usa el re-montaje al
    /// reconstruir el layout).
    /// </summary>
    public void Load(string path, double startAtMs = 0)
    {
        Unload();

        var kind = MediaKinds.FromPath(path);
        if (kind == MediaKind.None) return;

        MediaPath = path;
        Kind = kind;
        Title = Path.GetFileName(path);

        if (kind == MediaKind.Image)
        {
            LoadImage(path);
            RequestComfy(path);
            return;
        }

        // ⚠ ACÁ NO SE LLAMA A Play(). Se prepara el reproductor y el media, y se deja PENDIENTE.
        // Motivo, y es de los que se pagan caro: si le pedís Play() a libvlc sin haberle
        // asignado un HWND de salida, VLC no falla — ABRE SU PROPIA VENTANA y el video termina
        // flotando FUERA de la app. Eso es exactamente lo que pasaba al restaurar un board
        // guardado, porque ahí el Load() corre antes de que exista el VideoView.
        // El Play() lo dispara la vista vía StartPending(), ya con la superficie enganchada.
        var player = new MediaPlayer(VlcEngine.Instance) { EnableMouseInput = false, EnableKeyInput = false };
        _pending = NewMediaAt(path, startAtMs);

        Player = player;
        IsPlaying = false;
        ApplyRate();

        // La duración todavía no se conoce (VLC recién está abriendo el archivo). Los markers
        // se inicializan a "clip entero" en el primer tick que ya tenga Length válido.
        DurationMs = 0;
        LoopStartMs = 0;
        LoopEndMs = 0;
        OnPropertyChanged(nameof(HasMedia));

        // La onda del track: solo audio por ahora. Corre aparte y llega cuando llega; el clip
        // suena desde ya con la timeline lisa.
        if (kind == MediaKind.Audio) RequestWaveform(path);
        RequestComfy(path);
    }

    /// <summary>
    /// Un Media NUEVO para <paramref name="path"/> que arranca en <paramref name="startAtMs"/>.
    /// TODO arranque de reproducción pasa por acá (carga, re-montaje, relanzamiento del loop,
    /// cambio original ↔ ping-pong), y SIEMPRE con un Media recién creado: ver bug 5 en el
    /// CLAUDE.md — las opciones de un Media sobreviven a Stop()+Play(), así que reusar uno con
    /// <c>:start-time</c> relanza en la posición vieja.
    /// </summary>
    private static LibVLCSharp.Shared.Media NewMediaAt(string path, double startAtMs)
    {
        var media = VlcEngine.NewMedia(path);
        if (startAtMs > 0)
        {
            // El punto de arranque se pasa como OPCIÓN DEL MEDIA y no como un seek después del
            // Play(). Un seek inmediato al Play todavía encuentra el input sin abrir del todo y
            // se ignora la mitad de las veces; :start-time lo resuelve VLC al abrir el archivo.
            //
            // ⚠ InvariantCulture NO es opcional: en un Windows en español el separador decimal
            // es la coma, y ":start-time=12,4" para VLC es basura. Perderías la posición sin
            // ningún error visible.
            var seconds = (startAtMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            media.AddOption($":start-time={seconds}");
        }

        // ⚠ Un AUDIO no tiene superficie: su VideoView está colapsado (el ícono + nombre ocupan
        // el sector, ver SectorView). Si el archivo trae igual una pista de video (portada como
        // stream en un .mka, un .ogg con Theora), VLC crearía un vout SIN HWND y abriría su
        // ventana propia — el bug 1 por otra puerta. ":no-video" le saca la pista de video al
        // input: no hay vout, no hay ventana, y el audio suena igual. Va acá porque TODO arranque
        // pasa por este método (carga, relanzamiento del loop, correr una vez).
        if (MediaKinds.FromPath(path) == MediaKind.Audio) media.AddOption(":no-video");
        return media;
    }

    /// <summary>
    /// Arranca la reproducción que <see cref="Load"/> dejó pendiente. La llama la VISTA, y solo
    /// después de haber enganchado el MediaPlayer a su superficie de video — que es la única
    /// forma de garantizar que VLC dibuje ADENTRO de la app y no en una ventana propia.
    /// Es idempotente: llamarla dos veces no reinicia nada.
    /// </summary>
    public void StartPending()
    {
        if (_pending is null || Player is null) return;

        var media = _pending;
        _pending = null;

        // Para tools/test-replace.ps1: con qué ventana arranca cada clip. Es lo que demostró que
        // la ventana suelta del reemplazo NO era un HWND en cero (ver StartWhenSurfaceReady).
        // src= dice QUÉ archivo arranca: tools/test-pingpong.ps1 distingue así el generado del original.
        DiagLog.Write($"play {Title} hwnd=0x{Player.Hwnd:X} src={_playbackPath ?? MediaPath}");
        Player.Play(media);
        // Después del Play, libvlc se queda con su propia referencia al media: soltar la nuestra
        // acá es correcto y evita filtrar un objeto nativo por cada clip cargado.
        media.Dispose();

        // El reloj de la extrapolación arranca AHORA, no cuando se preparó el clip: entre una
        // cosa y la otra pasa la espera de la superficie y de las liberaciones (cientos de ms), y
        // el primer Tick se los sumaba al playhead — visto en el DiagLog como un salto hacia
        // adelante seguido de un retroceso apenas arrancaba el ping-pong.
        Reanchor(_playMs);

        IsPlaying = true;
        ApplyAudio();
        ApplyRate();
    }

    /// <summary>
    /// Foto de lo que hace único a este sector: el media y todos sus ajustes. Se usa para
    /// MOVER contenido de un sector a otro arrastrando.
    ///
    /// Se mueve la DESCRIPCIÓN del media, no el MediaPlayer: un reproductor de VLC está atado a
    /// la ventana de salida donde arrancó, así que pasarlo de un sector a otro lo dejaría
    /// dibujando en el HWND equivocado (mismo motivo por el que existe Remount). Recargar el
    /// clip en destino cuesta un re-decode, y es una acción deliberada del usuario: se banca.
    /// </summary>
    public readonly record struct MediaSnapshot(
        string? Path,
        string? MissingPath,
        double PositionMs,
        double LoopStartMs,
        double LoopEndMs,
        bool LoopEnabled,
        int Volume,
        bool IsMuted,
        bool PingPong,
        PhotoEffect PhotoEffect = PhotoEffect.None,
        string? Note = null);

    /// <summary>
    /// ⚠ PositionMs es SIEMPRE tiempo ORIGINAL (también en ping-pong): el destino recarga el
    /// clip original desde ahí, y si el ping-pong viaja encendido, lo regenera (o lo toma del
    /// caché) y se pasa al generado solo — ver <see cref="Restore"/>.
    /// </summary>
    public MediaSnapshot TakeSnapshot() => new(
        MediaPath, MissingPath, PositionMs, LoopStartMs, LoopEndMs, LoopEnabled, Volume, IsMuted, PingPong, PhotoEffect, Note);

    /// <summary>Aplica una foto tomada con <see cref="TakeSnapshot"/>. Vacía el sector si la foto está vacía.</summary>
    public void Restore(MediaSnapshot snapshot)
    {
        Unload();

        Volume = snapshot.Volume;
        IsMuted = snapshot.IsMuted;

        if (snapshot.MissingPath is { Length: > 0 } missing)
        {
            MarkMissing(missing);
        }
        else if (snapshot.Path is { Length: > 0 } path)
        {
            // Se retoma desde donde iba: mover un clip de celda no debería costarte el punto
            // en el que estabas mirando.
            Load(path, snapshot.PositionMs);
        }
        else
        {
            return; // La foto estaba vacía: el sector queda vacío y listo.
        }

        LoopStartMs = snapshot.LoopStartMs;
        LoopEndMs = snapshot.LoopEndMs;
        LoopEnabled = snapshot.LoopEnabled;
        // Después del Load (que lo resetea vía Unload): el efecto viaja con su foto.
        PhotoEffect = snapshot.PhotoEffect;
        // La nota también es de la foto: viaja con ella (Load/MarkMissing la acaban de borrar).
        Note = snapshot.Note;

        // ÚLTIMO, después de los markers: prenderlo pide la generación con la zona que ya quedó
        // puesta. El clip arranca con el original (desde donde iba) y se pasa al generado cuando
        // está listo — con el caché caliente (intercambiar, fijar) es cosa de milisegundos.
        PingPong = snapshot.PingPong;
    }

    private void LoadImage(string path)
    {
        // CacheOption.OnLoad es OBLIGATORIO acá: sin él, WPF deja el archivo ABIERTO mientras la
        // imagen viva, y el usuario no puede mover ni borrar el archivo mientras el board esté
        // abierto. Con OnLoad se lee entero a memoria y se suelta el handle al instante.
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze(); // Freeze = compartible entre threads y más barato de renderizar.

        ImageSource = bmp;
        OnPropertyChanged(nameof(HasMedia));
    }

    /// <summary>
    /// Marca el sector como "el archivo que tenía ya no está". Conserva el path y el nombre para
    /// que puedas ver QUÉ falta, y los markers de loop quedan intactos: si volvés a vincular el
    /// mismo clip, la zona que marcaste sigue ahí.
    /// </summary>
    public void MarkMissing(string path)
    {
        Unload();
        MissingPath = path;
        Title = Path.GetFileName(path);
    }

    /// <summary>
    /// Pone un archivo en el sector haciendo lo correcto según su estado.
    ///
    /// Es EL punto de entrada para "cargar este path acá", venga de donde venga: soltar un
    /// archivo, el botón de elegir, o pegar con Ctrl+V. Centraliza la única regla que hay que
    /// respetar siempre — si el sector estaba huérfano se RE-VINCULA (conservando los markers
    /// que te costó ajustar), y si tenía otro clip se REEMPLAZA (y ahí los markers sí se
    /// resetean: son de otro video, mantenerlos marcaría una zona sin sentido).
    ///
    /// Antes esta decisión estaba repetida en cada punto de entrada, que es exactamente como se
    /// termina con un camino que se olvidó de conservar los markers.
    /// </summary>
    public void Adopt(string path)
    {
        if (IsMissing) Relink(path);
        else Load(path);
    }

    /// <summary>
    /// Re-vincula un sector huérfano a un archivo, conservando sus markers de loop. Es la razón
    /// de ser de todo el mecanismo de "missing": moviste la carpeta, apuntás de nuevo al clip y
    /// no perdiste el trabajo de marcar la zona.
    /// </summary>
    public void Relink(string path)
    {
        var loopStart = LoopStartMs;
        var loopEnd = LoopEndMs;
        var loopEnabled = LoopEnabled;
        var pingPong = PingPong;
        var photoEffect = PhotoEffect;
        var note = Note;

        Load(path);

        // Re-vincular es "el mismo clip, en otro lado": el efecto elegido y la nota se conservan.
        PhotoEffect = photoEffect;
        Note = note;
        LoopStartMs = loopStart;
        LoopEndMs = loopEnd;
        LoopEnabled = loopEnabled;
        // El ping-pong es un ajuste de la zona, igual que los markers: re-vincular lo conserva.
        PingPong = pingPong;
    }

    /// <summary>
    /// Re-monta el clip conservando el punto donde iba y los markers de loop.
    ///
    /// ⚠ Esto existe por una limitación REAL del VideoView, no por capricho: libvlc fija su
    /// ventana de salida en el momento del Play(). Cambiarle el HWND a un reproductor que YA
    /// está corriendo NO mueve el video — sigue dibujando en la ventana vieja. Y al reconstruir
    /// el layout (partir o cerrar un sector) los VideoView se destruyen y se crean de nuevo.
    /// Sin este re-montaje, partir un sector deja su clip dibujando en una ventana muerta.
    ///
    /// El día que migremos a custom rendering (WriteableBitmap) esto SE BORRA: sin HWND de por
    /// medio, re-parentar la superficie es gratis y el clip ni se entera.
    ///
    /// El clip vuelve REPRODUCIENDO aunque estuviera pausado. Es deliberado: re-montar pausado
    /// obliga a VLC a decodificar un frame para mostrarlo, y la mitad de las veces te deja el
    /// sector en negro — peor que la pequeña sorpresa de que arranque.
    ///
    /// ⚠ Un clip que TODAVÍA NO arrancó (<see cref="_pending"/> no es null) NO se re-monta.
    /// Nunca se reprodujo en ninguna superficie, así que no hay ventana vieja de la que
    /// rescatarlo: la vista nueva lo arranca sola vía StartPending. Re-montarlo era cargar el
    /// archivo DOS VECES — y era el caso de TODO sector al abrir un board, porque LoadFrom deja
    /// los clips pendientes y ReplaceRoot → Rebuild llamaba a Remount sobre cada uno.
    /// </summary>
    public void Remount()
    {
        if (_pending is not null) return;
        // ⚠ Solo VIDEO. Un audio no está atado a ningún HWND (arranca con ":no-video", ver
        // NewMediaAt): sobrevive a la reconstrucción del layout tal cual, sin reabrir el archivo
        // ni cortar el sonido. Re-montarlo sería un hipo audible por nada.
        if (Kind != MediaKind.Video || MediaPath is not { } path) return;

        // En ping-pong se re-monta EL GENERADO, desde el punto del generado donde iba: pasar por
        // el original sería un segundo cambio de archivo (original → generado) por nada. Es un
        // Media nuevo con su :start-time, como todo arranque (bug 5), y el loop vuelve a 0 con
        // un seek sobre ESE media, nunca con Stop()+Play() — así el :start-time no se re-aplica.
        if (_playbackPath is { } generated)
        {
            SwitchPlayback(generated, _playMs);
            return;
        }

        var position = PositionMs;
        var duration = DurationMs;
        var loopStart = LoopStartMs;
        var loopEnd = LoopEndMs;
        var loopEnabled = LoopEnabled;
        var pingPong = PingPong;
        var note = Note;
        var comfy = Comfy;
        var (trackZoom, trackStart) = (TrackZoom, TrackViewStartMs);
        var (imageZoom, centerX, centerY) = (ImageZoom, ImageCenterX, ImageCenterY);

        Load(path, position);

        // Los zooms son del usuario mirando ESTE clip: un cambio de layout no los toca. El crop del
        // player NUEVO lo re-aplica la vista cuando aparece su vout (SectorView.ApplyVideoCrop).
        (TrackZoom, TrackViewStartMs) = (trackZoom, trackStart);
        (ImageZoom, ImageCenterX, ImageCenterY) = (imageZoom, centerX, centerY);

        // Load() resetea el estado del clip; los markers son del USUARIO y tienen que sobrevivir
        // a un cambio de layout. La duración se restaura para que la timeline no parpadee a cero
        // mientras VLC vuelve a abrir el archivo.
        DurationMs = duration;
        LoopStartMs = loopStart;
        LoopEndMs = loopEnd;
        LoopEnabled = loopEnabled;
        // ⚠ La nota es del usuario, como los markers: partir o cerrar OTRO sector no la borra.
        Note = note;
        // La metadata es del MISMO archivo: se conserva para que la tira no parpadee (colapsar y volver
        // a abrir achicaría el video dos veces) mientras la relectura —del caché— llega.
        Comfy = comfy;
        // Ping-pong pedido pero todavía no activo (generando, o con error): se vuelve a pedir.
        PingPong = pingPong;
    }

    /// <summary>
    /// Vacía el sector y libera el reproductor.
    ///
    /// La parte cara (el Stop() bloqueante de libvlc) NO corre acá: se delega a
    /// <see cref="VlcEngine.Release"/>, que la hace en otro hilo y en paralelo con los demás
    /// sectores. Todo lo que queda en este método es barato y es del hilo de UI.
    /// </summary>
    public void Unload()
    {
        // Un media pendiente nunca llegó a reproducirse: soltarlo es liberar un objeto, no
        // detener nada. Barato, se queda en el hilo de UI.
        _pending?.Dispose();
        _pending = null;

        // Una generación en curso para el clip que se va se MATA: nadie va a mirar su resultado.
        CancelPingPong();
        CancelRunOnce();
        CancelWaveform();
        Waveform = null;
        CancelComfy();
        Comfy = null;

        var player = Player;

        // ⚠ ORDEN CRÍTICO: desenganchar ANTES de liberar. Player = null dispara SyncRender en la
        // vista, que suelta el VideoView del reproductor. Recién con eso hecho se lo entrega a
        // otro hilo para detenerlo; al revés, el render de VLC escribiría sobre una ventana
        // que ya no existe.
        Player = null;

        // A partir de acá el nodo ya no tiene NADA que ver con ese player: si en la misma vuelta
        // se le carga otro clip (Load llama a Unload), el nuevo arranca mientras el viejo se
        // detiene en paralelo, sin compartir ningún estado.
        if (player is not null) VlcEngine.Release(player);

        // El generado se suelta DESPUÉS de entregar el player: se borra cuando ese Stop() termina
        // (mientras tanto VLC lo tiene abierto). Ver PingPongRenderer.Release.
        if (_playbackPath is { } generated) PingPongRenderer.Release(generated);
        _playbackPath = null;
        _ppKey = null;
        _ppLengthMs = 0;
        _playMs = 0;
        PlaysPingPongFile = false;

        ImageSource = null;
        MediaPath = null;
        MissingPath = null;
        Kind = MediaKind.None;
        Title = "Sector vacío";
        IsPlaying = false;
        DurationMs = 0;
        PositionMs = 0;
        LoopStartMs = 0;
        LoopEndMs = 0;
        // El ping-pong es de la zona de ESTE clip, igual que los markers: un sector vaciado (o que
        // recibe otro clip) arranca sin él. Quien quiere conservarlo (Relink, Remount, Restore)
        // lo vuelve a poner DESPUÉS, igual que hace con los markers.
        PingPong = false;
        PhotoEffect = PhotoEffect.None;
        Note = null;
        ResetZoom();
        PingPongStatus = PingPongStatus.Off;
        PingPongError = null;
        OnPropertyChanged(nameof(HasMedia));
    }

    public void TogglePlay()
    {
        // Play/pausa del usuario manda sobre "correr una vez": se cancela para ESTE sector.
        CancelRunOnce();
        if (Player is null) return;

        // Clip cargado pero nunca arrancado (la vista todavía no lo disparó): el primer play
        // es el arranque, no un "reanudar".
        if (_pending is not null)
        {
            // ⚠ Salvo que haya un player viejo deteniéndose: su vout puede tener todavía la
            // ventana de este sector, y un Play() ahora terminaría en una ventana propia de VLC
            // (ver SectorView.StartWhenSurfaceReady). La vista ya tiene agendado el arranque para
            // cuando se libere; el Espacio no puede adelantarlo.
            if (!VlcEngine.WhenReleased().IsCompleted) return;
            StartPending();
            return;
        }

        if (Player.IsPlaying)
        {
            Player.SetPause(true);
            IsPlaying = false;
        }
        else
        {
            // Si el clip terminó, VLC queda en estado Ended y Play() no reanuda: hay que
            // relanzarlo. Va por RestartFrom y no por Stop+Play a secas por el mismo motivo que
            // el loop: un Play() sin media nuevo re-aplica el `:start-time` viejo.
            if (Player.State is VLCState.Ended or VLCState.Stopped)
            {
                // En ping-pong, el principio del loop es el 0 del archivo GENERADO (= marker A).
                // Pasarle LoopStartMs acá sería meter un tiempo ORIGINAL en el reloj del generado.
                RestartFrom(_playbackPath is not null ? 0 : LoopEnabled ? LoopStartMs : 0);
            }
            else
            {
                Player.SetPause(false);
            }
            IsPlaying = true;
        }
    }

    /// <summary>
    /// CONGELA el sector mientras dura un arrastre de splitter.
    ///
    /// Redimensionar con varios clips corriendo se ponía inusable, y el motivo es concreto: cada
    /// sector con video hostea una VENTANA NATIVA (el HWND del VideoView) más la ventana de
    /// overlay de LibVLCSharp. Al arrastrar el divisor, WPF re-layoutea en CADA píxel del
    /// movimiento → esas ventanas se reposicionan y se redimensionan decenas de veces por
    /// segundo, y el vout de VLC tiene que reconfigurar su superficie de salida en cada una,
    /// mientras además sigue decodificando. Con dos videos ya se nota; con seis el arrastre se
    /// vuelve un slideshow y quedan rastros de imagen vieja pegados en la pantalla.
    ///
    /// La cura ataca las DOS mitades del problema, y hacen falta las dos:
    /// - Se PAUSA el clip → el decodificador deja de empujar frames a una ventana que se está
    ///   moviendo.
    /// - La vista COLAPSA el VideoView (<c>SectorView.SetFrozen</c>) → la ventana nativa sale
    ///   del layout, así que ni siquiera se la reposiciona durante el arrastre.
    ///
    /// ⚠ Solo se recuerda para reanudar lo que estaba REPRODUCIENDO de verdad. Un clip pausado a
    /// mano, o uno terminado (Ended), no tiene que arrancar solo porque el usuario movió un
    /// divisor: eso sería la app tomando una decisión que el usuario ya había tomado al revés.
    /// </summary>
    public void Freeze()
    {
        if (IsFrozen) return;
        IsFrozen = true;
        _resumeAfterThaw = false;

        // ⚠ Se mira TAMBIÉN nuestro IsPlaying, no solo el de VLC. Un clip recién arrancado pasa
        // unos cientos de ms en Opening/Buffering, y ahí player.IsPlaying todavía es false: sin
        // esta segunda condición, cambiar de pestaña justo después de abrir un board dejaba ese
        // clip decodificando en una pestaña que no se ve (y sin anotarlo para reanudar).
        if (Player is { } player && _pending is null && (player.IsPlaying || IsPlaying))
        {
            player.SetPause(true);
            _resumeAfterThaw = true;
        }

        // Para tools/test-dock.ps1: "el clip del panel fijado NUNCA se congela al cambiar de
        // pestaña" se prueba contando estas líneas. Solo con AMPZ_DIAG_LOG.
        DiagLog.Write($"freeze {Title}");
    }

    /// <summary>
    /// Descongela: devuelve el clip a Play si lo habíamos pausado nosotros.
    ///
    /// ⚠ Se reinicia el enfriamiento del loop. Durante el congelado el Tick no corrió, así que
    /// EnforceLoop vuelve a mirar el clip después de un hueco arbitrario (lo que el usuario haya
    /// tardado en arrastrar); darle un margen antes de que pueda saltar evita que el primer tick
    /// posterior lea un estado transitorio de VLC recién despausado y relance el clip de prepo.
    /// </summary>
    public void Thaw()
    {
        if (!IsFrozen) return;
        IsFrozen = false;

        if (_resumeAfterThaw && Player is { } player) player.SetPause(false);
        _resumeAfterThaw = false;

        // La velocidad pudo cambiar mientras la pestaña estaba de fondo (MainWindow la empuja a
        // todas, pero cuesta nada re-asegurarla acá).
        ApplyRate();

        _lastSeekTick = Environment.TickCount64;
        _seekCooldownMs = ReseekCooldownMs;

        // ⚠ Se reancla la estimación del playhead al valor REAL de VLC. El ancla de antes del
        // congelado tiene un TickCount viejo (segundos, o minutos si la pestaña estuvo en segundo
        // plano), así que el primer Tick le sumaría el techo de extrapolación entero: un salto
        // de hasta 600ms inventado que, cerca del marker B, dispara un loop que nadie pidió.
        if (Player is { } p && p.Time is var t and >= 0) Reanchor(t);
    }

    /// <summary>
    /// Relanza el clip desde <paramref name="ms"/> construyendo un Media NUEVO.
    ///
    /// ⚠ Esto NO es lo mismo que `Player.Stop(); Player.Play();`, y confundirlos fue un bug
    /// reportado ("después de mover el clip de celda, al terminar vuelve a arrancar en cualquier
    /// lado y no respeta el marker"). Motivo: la opción `:start-time` que usan Restore/Remount
    /// para retomar el clip donde iba vive en el OBJETO MEDIA, no en la llamada a Play(). Un
    /// Play() sin argumentos relanza ESE MISMO media → VLC vuelve a aplicar el `:start-time` y
    /// el clip reinicia en la posición vieja en vez de en el marker A. Con A en 0 no había ni
    /// seek correctivo que lo salvara, así que el clip quedaba loopeando desde un punto
    /// arbitrario para siempre.
    ///
    /// Con un Media nuevo el punto de arranque lo decidimos NOSOTROS en cada vuelta, y además
    /// lo resuelve VLC al abrir el archivo — no depende de que un seek post-Play prenda (que es
    /// justo lo que no se puede garantizar recién relanzado).
    /// </summary>
    private void RestartFrom(double ms)
    {
        // ⚠ ms es tiempo del archivo QUE SE REPRODUCE (el generado, en ping-pong). Y el archivo
        // que se relanza es ese mismo: relanzar el original en medio del ping-pong sería salirse
        // del modo sin que nadie lo pidiera.
        if (Player is null || (_playbackPath ?? MediaPath) is not { } path) return;

        var media = NewMediaAt(path, ms);

        // Stop() antes de Play() es obligatorio: desde el estado Ended, Play() solo no rearranca.
        Player.Stop();
        Player.Play(media);
        media.Dispose(); // libvlc se queda con su propia referencia.

        SetPlayPosition(ms);
        Reanchor(ms);
        _lastSeekTick = Environment.TickCount64;
        _seekCooldownMs = RelaunchCooldownMs;
        IsPlaying = true;
        ApplyAudio();
        ApplyRate();
    }

    /// <summary>
    /// Busca en el clip. <paramref name="ms"/> es tiempo ORIGINAL: es lo que manda la timeline
    /// (el click en el riel), que siempre habla del clip que soltó el usuario.
    ///
    /// En ping-pong se traduce a la IDA del generado (<see cref="PingPongMath.FromOriginal"/>):
    /// cada punto de la zona aparece dos veces en el archivo y la ida es la lectura obvia de
    /// "llevame acá" — de ahí el clip avanza, como en el modo normal. No se sale del ping-pong:
    /// un click no es un pedido de cambiar de modo, y salir costaría un re-montaje.
    /// </summary>
    public void SeekTo(double ms)
    {
        CancelRunOnce();   // un click en la timeline es el usuario tomando el control
        if (_playbackPath is not null) SeekPlayback(PingPongMath.FromOriginal(ms, _ppStartMs, _ppEndMs));
        else SeekPlayback(ms);
    }

    /// <summary>Seek en el tiempo del archivo que reproduce VLC. Ver <see cref="_playMs"/>.</summary>
    private void SeekPlayback(double ms)
    {
        if (Player is null) return;
        var length = PlayLengthMs;
        var clamped = Math.Clamp(ms, 0, length > 0 ? length : Math.Max(0, ms));
        Player.Time = (long)clamped;
        SetPlayPosition(clamped);
        Reanchor(clamped);
        _lastSeekTick = Environment.TickCount64;
        _seekCooldownMs = ReseekCooldownMs;
    }

    /// <summary>
    /// Fija la posición de reproducción y el playhead VISIBLE a la vez, traduciendo si hace falta.
    /// Es el ÚNICO lugar donde el tiempo del generado se convierte en tiempo original: si la
    /// traducción estuviera repartida, tarde o temprano un camino se olvidaría de hacerla.
    /// </summary>
    private void SetPlayPosition(double playMs)
    {
        _playMs = playMs;
        PositionMs = _playbackPath is null
            ? playMs
            : PingPongMath.ToOriginal(playMs, _ppStartMs, _ppEndMs);
    }

    /// <summary>
    /// Reancla la estimación del playhead después de un salto deliberado (seek o relanzamiento).
    ///
    /// Sin esto, el primer Tick posterior al salto compara contra un ancla vieja: VLC todavía
    /// puede devolver la posición ANTERIOR por un par de vueltas, y la estimación arrastraría el
    /// playhead de vuelta al lugar del que acabamos de saltar.
    /// </summary>
    private void Reanchor(double ms)
    {
        _lastRealTimeMs = (long)ms;
        _lastRealTimeTick = Environment.TickCount64;
    }

    /// <summary>
    /// Latido del sector: lo llama el ÚNICO timer del board (no uno por celda — 8 DispatcherTimer
    /// compitiendo por la cola del Dispatcher es peor que uno que itera 8 sectores).
    /// Acá pasan dos cosas: refrescar la posición para la timeline, y hacer cumplir la zona de loop.
    ///
    /// ⚠ Todo el cálculo de posición y de loop corre en el tiempo del ARCHIVO QUE SE REPRODUCE
    /// (<see cref="_playMs"/>). Recién al final se traduce a tiempo original para la timeline
    /// (<see cref="SetPlayPosition"/>). En modo normal las dos cosas coinciden; en ping-pong no.
    /// </summary>
    public void Tick()
    {
        var player = Player;
        if (player is null || !MediaKinds.IsPlayable(Kind)) return;

        // Congelado = el usuario está arrastrando un splitter. No se refresca la posición ni se
        // hace cumplir el loop: el clip está pausado y no hay nada que vigilar. Ver Freeze().
        if (IsFrozen) return;

        // Length llega en -1 hasta que VLC terminó de abrir el archivo. En cuanto es válido,
        // fijamos la duración y, si el usuario todavía no marcó nada, la zona de loop arranca
        // cubriendo el CLIP ENTERO — un clip recién soltado tiene que loopear de punta a punta
        // sin que toques un solo marker.
        var length = player.Length;
        if (length > 0 && _playbackPath is not null)
        {
            // ⚠ El largo del GENERADO no es la duración del clip: DurationMs es del ORIGINAL (la
            // timeline mapea el clip entero) y no se toca. Pisarla con el largo del generado
            // estiraría la timeline al doble y los markers quedarían en cualquier lado.
            if (Math.Abs(_ppLengthMs - length) > 1)
            {
                _ppLengthMs = length;
                ApplyAudio();
                ApplyRate();
            }
        }
        else if (length > 0 && Math.Abs(DurationMs - length) > 1)
        {
            DurationMs = length;
            if (LoopEndMs <= LoopStartMs)
            {
                _settingDefaultZone = true;
                try { LoopEndMs = length; }
                finally { _settingDefaultZone = false; }
            }

            // El media acaba de abrir de verdad: recién ahora VLC tiene salida de audio y
            // acepta el volumen. Ver ApplyAudio. La velocidad, por las dudas, también.
            ApplyAudio();
            ApplyRate();

            // Y recién ahora se conoce la zona efectiva: un ping-pong pedido antes (al abrir un
            // board, al soltar el clip y apretar P enseguida) estaba esperando esto.
            if (PingPong) RequestPingPong(debounce: false);
        }

        var playLength = PlayLengthMs;
        var ended = player.State is VLCState.Ended or VLCState.Stopped;

        // ⚠ Time devuelve -1 cuando el clip TERMINÓ. Colapsarlo a 0 (como se hacía antes) era un
        // bug feo: con la posición en cero, "¿pasé el marker B?" da falso y "¿estoy antes del
        // marker A?" también (A suele estar en 0) → NINGUNA condición del loop se cumplía y el
        // clip se quedaba muerto al final. Se manifestaba justo con la zona por defecto (todo el
        // clip), y desaparecía al mover B hacia adentro, porque ahí el playhead cruza B ANTES de
        // que VLC llegue a Ended.
        var time = player.Time;
        if (time >= 0)
        {
            // Cada lectura NUEVA reancla la estimación. La comparación es contra el último valor
            // real y no contra la posición a propósito: la posición está extrapolada, así que casi
            // nunca coincide con lo que devuelve VLC y el ancla no se movería nunca.
            if (time != _lastRealTimeMs)
            {
                _lastRealTimeMs = time;
                _lastRealTimeTick = Environment.TickCount64;
            }

            // Entre saltos de VLC el playhead lo lleva el reloj. Solo mientras REPRODUCE: en
            // pausa el tiempo no corre, y estimar ahí haría que el playhead se fuera solo con el
            // video quieto. Ver MaxExtrapolationMs.
            // ⚠ Escalado por la VELOCIDAD global: el reloj de pared no es tiempo del clip. Sin
            // esto, a 0,5× el playhead estimado corre al doble de lo real y el loop corta antes de
            // B (y a 2× se pasa). El techo sigue siendo de reloj. Ver PlaybackSpeed.ExtrapolatedMs.
            var elapsed = player.IsPlaying
                ? PlaybackSpeed.ExtrapolatedMs(Environment.TickCount64 - _lastRealTimeTick, MaxExtrapolationMs, GlobalRate)
                : 0;

            var estimated = _lastRealTimeMs + elapsed;
            SetPlayPosition(playLength > 0 ? Math.Min(estimated, playLength) : estimated);
        }
        else if (ended && playLength > 0) SetPlayPosition(playLength);

        IsPlaying = player.IsPlaying;

        // Para tools/test-pingpong.ps1: el playhead en tiempo ORIGINAL mientras suena el
        // generado. Es lo que prueba que la timeline va para adelante Y para atrás. ~10 por
        // segundo alcanza y no ensucia el log. Solo con AMPZ_DIAG_LOG.
        if (_playbackPath is not null && DiagLog.Enabled && ++_ppDiagTicks % 3 == 0)
            DiagLog.Write($"pppos {Title} {PositionMs:0} play={_playMs:0}");

        EnforceLoop(ended);
    }

    private void EnforceLoop(bool ended)
    {
        var length = PlayLengthMs;
        if (Player is null || length <= 0) return;

        // Preparando la corrida: el clip está pausado en A esperando la largada. El loop no
        // vigila (A puede estar "fuera de zona" un instante mientras el seek aterriza).
        if (_runOnce == RunOnceState.Preparing) return;
        var runOnce = _runOnce == RunOnceState.Running;

        double start, end;
        if (_playbackPath is not null && runOnce)
        {
            // Correr una vez en ping-pong = solo la IDA del generado, [0, d): es el tramo A→B
            // hacia adelante y no obliga a re-montar al original (cientos de ms de desfase).
            start = 0;
            end = _ppEndMs - _ppStartMs;
            if (end <= 0) end = length;
        }
        else if (_playbackPath is not null)
        {
            // PING-PONG: la zona es el archivo generado ENTERO hasta el final de la vuelta (2d),
            // en tiempo del generado. Los markers NO entran acá: pueden estar moviéndose (el
            // archivo nuevo se está generando) y el que suena es el VIEJO, hecho con otra zona.
            // Y el LOOP del usuario tampoco: el ping-pong es un loop por definición (apagar LOOP
            // apaga el ping-pong, ver OnLoopEnabledChanged).
            start = 0;
            end = PingPongMath.LoopEndMs(_ppStartMs, _ppEndMs);
            if (end <= 0) end = length;
        }
        else
        {
            // La corrida usa la zona A→B aunque el LOOP esté apagado (decisión del usuario).
            if (!LoopEnabled && !runOnce) return;

            // La zona se sanea en cada vuelta en vez de confiar en los campos crudos: si LoopEnd
            // todavía no se inicializó, o quedó fuera de rango por un board editado a mano, el
            // loop igual funciona sobre el clip entero en vez de no hacer nada. Es la MISMA regla
            // que usa el ping-pong para decidir qué zona invertir (PingPongMath.EffectiveZone).
            (start, end) = PingPongMath.EffectiveZone(LoopStartMs, LoopEndMs, DurationMs);
        }

        // Se cierra la zona un poco antes del final REAL para que el loop sea un seek y no una
        // reapertura del archivo (que es el intervalo negro). Ver TailGuardMs.
        //
        // ⚠ Es un Min, así que a un marker B puesto a mitad de clip NO lo toca: ahí
        // `length - TailGuardMs` es más grande y gana el marker del usuario. Solo muerde
        // cuando B está pegado al final, que es justo el caso de la zona por defecto. En
        // ping-pong NO muerde nunca: el colchón del generado (PingPongMath.PadMs) deja el final
        // de la vuelta 400 ms antes del final del archivo.
        //
        // Las dos condiciones son guardas de cordura, no adorno:
        //  - clips MUY cortos (un gif de medio segundo) no tienen 150ms para regalar;
        //  - si el usuario puso A casi al final, recortar dejaría end <= start → "ya pasaste B"
        //    daría verdadero en cada tick y el clip quedaría en una ráfaga de seeks.
        // ⚠ Los dos márgenes son "unos ticks de aire" medidos en tiempo del CLIP: a más de 1× un
        // tick de 33 ms de reloj avanza más clip, así que se estiran con la velocidad (a 2×, el
        // doble). Abajo de 1× se dejan como están: achicarlos solo quitaría margen.
        var speed = Math.Max(1, GlobalRate);
        var loopGuard = LoopGuardMs * speed;
        var tail = length - TailGuardMs * speed;
        if (length > 1000 && tail > start + loopGuard) end = Math.Min(end, tail);

        if (Environment.TickCount64 - _lastSeekTick < _seekCooldownMs) return;

        if (runOnce)
        {
            // Llegó a B (o terminó): se PAUSA ahí, con el último cuadro a la vista, y se sale del
            // modo. Sin relanzar: es "una vez". El margen de cola (TailGuardMs) hace que con B =
            // final del clip se pause ANTES de Ended, que dejaría la superficie en negro.
            if (!ended && _playMs < end - loopGuard) return;
            _runOnce = RunOnceState.None;
            if (!ended) Player.SetPause(true);
            IsPlaying = false;
            return;
        }

        // TRES casos disparan la vuelta al marker A:
        //  1) el clip TERMINÓ — el caso de la zona por defecto, donde el playhead nunca llega a
        //     "cruzar" B porque VLC corta el stream primero;
        //  2) el playhead llegó (o está por llegar) al marker B — el loop normal, a mitad de clip;
        //  3) el playhead quedó ANTES del marker A — pasa al arrastrar A hacia adelante mientras
        //     reproduce. Sin este caso el video seguiría corriendo fuera de la zona marcada.
        var pastEnd = _playMs >= end - loopGuard;
        var beforeStart = _playMs < start - loopGuard;
        if (!ended && !pastEnd && !beforeStart) return;

        if (ended)
        {
            // Con el clip terminado, VLC NO acepta un seek: el input está cerrado. Hay que
            // relanzarlo, y SIEMPRE con un media nuevo apuntando al marker A — ver RestartFrom
            // para por qué reusar el media viejo reiniciaba el clip en una posición arbitraria.
            RestartFrom(start);
            return;
        }

        SeekPlayback(start);
    }

    #region Correr una vez (sincronizado)

    private enum RunOnceState { None, Preparing, Running }

    /// <summary>
    /// "Correr todo una vez" para ESTE sector. Es un override de TIEMPO DE EJECUCIÓN: no toca
    /// LoopEnabled ni PingPong ni los markers, no viaja en MediaSnapshot y BoardStore no lo ve —
    /// por eso arrancarlo no pinta el "•". Lo orquesta Board/RunOnce (dos fases).
    /// </summary>
    private RunOnceState _runOnce;

    /// <summary>Esperando que VLC llegue a Playing para recién ahí pausar y buscar A (un pause en Opening se pierde).</summary>
    private bool _runOnceAwaitOpen;

    /// <summary>Cuándo se pidió el seek a A en pausa: el cuadro tarda un momento en aterrizar.</summary>
    private long _runOnceSeekTick;

    /// <summary>Punto de largada en tiempo del archivo que reproduce VLC (0 en ping-pong = marker A).</summary>
    private double _runOnceStartPlayMs;

    /// <summary>Margen tras el seek en pausa antes de darlo por listo: ~4 latidos. El seek no es frame-exact igual.</summary>
    private const long RunOnceSettleMs = 150;

    private bool _settingDefaultZone;

    public bool IsRunningOnce => _runOnce != RunOnceState.None;

    /// <summary>
    /// Fase 1: pausa el clip y lo lleva a A, SIN arrancarlo. Volver a llamarlo con la corrida en
    /// curso la reinicia (el botón apretado de nuevo).
    ///
    /// ⚠ No usa RestartFrom salvo que VLC esté Ended/Stopped: RestartFrom reabre el archivo y son
    /// cientos de ms de desfase entre sectores, justo lo que la fase 2 existe para evitar.
    /// ⚠ Un clip PENDIENTE (sin superficie todavía) no puede pausarse ni buscarse: se le cambia el
    /// media pendiente por uno que arranca en A y corre cuando la vista lo dispare (bugs 1 y 6),
    /// sin sincronía — es el único caso que no sale alineado.
    /// </summary>
    public void BeginRunOnce()
    {
        // Quién corre lo decide el coordinador (RunOnce.Targets: video con player); acá solo se
        // prepara. Así el modelo se puede probar sin VLC.
        CancelRunOnce();

        _runOnceStartPlayMs = _playbackPath is not null
            ? 0
            : PingPongMath.EffectiveZone(LoopStartMs, LoopEndMs, DurationMs > 0 ? DurationMs : Math.Max(LoopEndMs, LoopStartMs)).Start;
        _runOnce = RunOnceState.Preparing;
        _runOnceAwaitOpen = false;
        _runOnceSeekTick = Environment.TickCount64;

        if (Player is not { } player) return;   // sin VLC (BoardProbe): solo el estado

        if (_pending is not null)
        {
            if ((_playbackPath ?? MediaPath) is { } path)
            {
                _pending.Dispose();
                _pending = NewMediaAt(path, _runOnceStartPlayMs);
                SetPlayPosition(_runOnceStartPlayMs);
            }
            _runOnce = RunOnceState.Running;
            return;
        }

        switch (player.State)
        {
            case VLCState.Playing or VLCState.Paused:
                PauseAtRunOnceStart(player);
                break;
            case VLCState.Ended or VLCState.Stopped or VLCState.Error:
                RestartFrom(_runOnceStartPlayMs);
                _runOnceAwaitOpen = true;
                break;
            default:   // Opening / Buffering / NothingSpecial: se espera a Playing
                _runOnceAwaitOpen = true;
                break;
        }
    }

    private void PauseAtRunOnceStart(MediaPlayer player)
    {
        player.SetPause(true);
        SeekPlayback(_runOnceStartPlayMs);
        IsPlaying = false;
        _runOnceSeekTick = Environment.TickCount64;
    }

    /// <summary>
    /// ¿Listo para la largada? Lo consulta el coordinador cada ~15 ms. También empuja el paso
    /// pendiente: un clip que estaba abriendo se pausa y se lleva a A apenas llega a Playing.
    /// Un sector que ya no está preparando (cancelado, descargado, congelado) no frena a nadie.
    /// </summary>
    public bool PollRunOnceReady()
    {
        if (_runOnce != RunOnceState.Preparing || Player is not { } player || IsFrozen) return true;

        if (_runOnceAwaitOpen)
        {
            if (player.State != VLCState.Playing) return false;
            _runOnceAwaitOpen = false;
            PauseAtRunOnceStart(player);
            return false;
        }

        return player.State == VLCState.Paused &&
               Environment.TickCount64 - _runOnceSeekTick >= RunOnceSettleMs;
    }

    /// <summary>
    /// Fase 2: la largada. El coordinador la llama sobre TODOS en la misma vuelta del Dispatcher.
    /// Solo despausa (barato e inmediato): todo lo caro ya se pagó en la fase 1.
    /// </summary>
    public void GoRunOnce()
    {
        if (_runOnce != RunOnceState.Preparing) return;
        _runOnce = RunOnceState.Running;
        _runOnceAwaitOpen = false;

        // Espacio (pausar todo) llegó durante la preparación: la corrida entra en curso pero se
        // queda QUIETA en A. El Espacio siguiente (ResumeForAll) la larga, junto con los demás.
        if (_runOnceHeld)
        {
            _runOnceHeld = false;
            IsPlaying = false;
            return;
        }

        // Congelado (arrastre, pestaña de fondo, tapado por una expansión): arranca al descongelar.
        if (IsFrozen)
        {
            _resumeAfterThaw = true;
            return;
        }

        if (Player is not { } player) return;
        if (player.State == VLCState.Paused) player.SetPause(false);

        // El reloj de la extrapolación arranca en la largada, no cuando se pausó en A.
        Reanchor(_playMs);
        _lastSeekTick = Environment.TickCount64;
        _seekCooldownMs = ReseekCooldownMs;
        IsPlaying = true;
    }

    /// <summary>Sale del modo sin tocar el reproductor: lo que el usuario hizo manda.</summary>
    public void CancelRunOnce()
    {
        _runOnce = RunOnceState.None;
        _runOnceAwaitOpen = false;
        _runOnceHeld = false;
    }

    #endregion

    #region Pausar / reanudar TODO (Espacio)

    /// <summary>
    /// Espacio llegó con la corrida todavía PREPARANDO: el clip ya está (o va a estar) pausado en
    /// A, así que no hay nada que pausar en VLC — lo que hay que frenar es la LARGADA. GoRunOnce
    /// lo lee y deja la corrida en curso pero quieta. Ver <see cref="PauseForAll"/>.
    /// </summary>
    private bool _runOnceHeld;

    /// <summary>
    /// ¿Cuenta como "reproduciendo" para la regla del Espacio? (algo suena → pausar todo).
    /// Un sector PREPARANDO la corrida cuenta como que suena, salvo que ya lo hayan frenado: está a
    /// punto de largar, y el Espacio apretado justo después de Ctrl+R se lee como "pará".
    /// Lee solo el estado del nodo (lo refresca el Tick), así BoardProbe lo prueba sin VLC.
    /// </summary>
    public bool IsPlayingForAll => _runOnce == RunOnceState.Preparing ? !_runOnceHeld : IsPlaying;

    /// <summary>
    /// Pausa del Espacio "para todos". ⚠ NO es <see cref="TogglePlay"/>: aquél es el usuario
    /// tomando el control de UN sector y cancela la corrida; éste es un "pará un momento" sobre
    /// todo el board y la corrida SOBREVIVE — al reanudar sigue hasta B y se queda ahí.
    /// ⚠ Un clip PENDIENTE no se toca: no tiene superficie todavía (bugs 1 y 6) y la vista lo
    /// arranca sola cuando la tiene. Es el único que puede arrancar después de un "pausar todo".
    /// </summary>
    public void PauseForAll()
    {
        if (_runOnce == RunOnceState.Preparing)
        {
            _runOnceHeld = true;
            return;
        }

        if (Player is not { } player || _pending is not null) return;
        if (player.IsPlaying || IsPlaying) player.SetPause(true);
        IsPlaying = false;
    }

    /// <summary>
    /// Reanudar "para todos". El coordinador (Board/PlayAll) lo llama sobre todos en la MISMA
    /// vuelta del Dispatcher: acá solo hay un SetPause(false) + reanclar, barato e inmediato, para
    /// que salgan juntos — mismo criterio que la largada de la corrida (GoRunOnce).
    /// Un clip terminado (Ended) va por <see cref="RestartFrom"/>, como el play de siempre.
    /// </summary>
    public void ResumeForAll()
    {
        if (_runOnce == RunOnceState.Preparing)
        {
            _runOnceHeld = false;   // la largada del coordinador lo despausa con los demás
            return;
        }

        // Pendiente: lo arranca la vista con la superficie lista (bugs 1 y 6), nunca acá.
        if (Player is not { } player || _pending is not null) return;

        if (player.State is VLCState.Ended or VLCState.Stopped)
        {
            // Misma regla que TogglePlay; con la corrida en curso, desde su punto de largada.
            RestartFrom(_runOnce == RunOnceState.Running ? _runOnceStartPlayMs
                : _playbackPath is not null ? 0 : LoopEnabled ? LoopStartMs : 0);
            return;
        }

        player.SetPause(false);
        // El reloj de la extrapolación arranca ahora: el ancla de antes de la pausa es vieja y el
        // primer Tick le sumaría el techo entero (un salto inventado que cerca de B dispara el loop).
        Reanchor(_playMs);
        _lastSeekTick = Environment.TickCount64;
        _seekCooldownMs = ReseekCooldownMs;
        IsPlaying = true;
    }

    #endregion

    #region Onda del track (audio)

    private float[]? _waveform;

    /// <summary>
    /// Picos 0..1 del archivo ORIGINAL, repartidos parejo sobre <see cref="DurationMs"/> (los dibuja
    /// LoopTimeline, bindeado OneWay). null = sin onda: no es audio, todavía se está calculando, no
    /// hay ffmpeg o falló — en todos esos casos la timeline queda lisa, que es lo de siempre.
    /// Solo lectura desde afuera: la decide el nodo. Se asigna siempre en el hilo de UI (el await de
    /// <see cref="LoadWaveformAsync"/> vuelve al Dispatcher), así que el binding la ve sin saltos de hilo.
    /// </summary>
    public float[]? Waveform
    {
        get => _waveform;
        private set => SetProperty(ref _waveform, value);
    }

    private CancellationTokenSource? _wfCts;

    private void RequestWaveform(string path)
    {
        CancelWaveform();
        if (!WaveformExtractor.IsAvailable) return;
        _wfCts = new CancellationTokenSource();
        _ = LoadWaveformAsync(path, _wfCts.Token);
    }

    /// <summary>
    /// Cambio de clip, vaciado o cierre: la decodificación en curso se MATA (ffmpeg incluido), igual
    /// que la del ping-pong. Nadie va a mirar esa onda.
    /// </summary>
    private void CancelWaveform()
    {
        if (_wfCts is null) return;
        _wfCts.Cancel();
        _wfCts.Dispose();
        _wfCts = null;
    }

    private async Task LoadWaveformAsync(string path, CancellationToken ct)
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var peaks = await WaveformExtractor.GetOrCreateAsync(path, ct);

            // El sector pudo cambiar de clip mientras ffmpeg trabajaba.
            if (ct.IsCancellationRequested || MediaPath != path) return;
            Waveform = peaks;
            DiagLog.Write($"waveform {Title} {peaks.Length} picos {clock.ElapsedMilliseconds}ms");
        }
        catch (OperationCanceledException)
        {
            // Otro clip, vaciado o cierre. No es un error.
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            // Sin onda no se rompe nada: timeline lisa y el porqué en ampz-crash.log + DiagLog.
            WaveformExtractor.LogFailure(path, ex);
        }
    }

    #endregion

    #region Metadata de ComfyUI (runtime)

    private Media.Comfy.ComfyMetadata? _comfy;

    /// <summary>
    /// Los grafos de ComfyUI embebidos en el archivo ORIGINAL (null: no tiene, se está leyendo, es una
    /// imagen/video común o el archivo falta). ⚠ De TIEMPO DE EJECUCIÓN: se relee de disco (con caché,
    /// <see cref="Media.Comfy.ComfyMetadataCache"/>), no se persiste ni viaja en MediaSnapshot. Se asigna
    /// siempre en el hilo de UI (el await vuelve al Dispatcher), como la onda. La leen el ⓘ de la cabecera
    /// y la tira de campos fijados (SectorView).
    /// </summary>
    public Media.Comfy.ComfyMetadata? Comfy
    {
        get => _comfy;
        private set => SetProperty(ref _comfy, value);
    }

    private CancellationTokenSource? _comfyCts;

    private void RequestComfy(string path)
    {
        CancelComfy();
        _comfyCts = new CancellationTokenSource();
        _ = LoadComfyAsync(path, _comfyCts.Token);
    }

    private void CancelComfy()
    {
        if (_comfyCts is null) return;
        _comfyCts.Cancel();
        _comfyCts.Dispose();
        _comfyCts = null;
    }

    private async Task LoadComfyAsync(string path, CancellationToken ct)
    {
        try
        {
            // El caché nunca tira (loguea [comfy] y devuelve null): acá solo se descarta una lectura
            // que llegó tarde, cuando el sector ya tiene otro clip.
            var metadata = await Media.Comfy.ComfyMetadataCache.ReadAsync(path, ct);
            if (ct.IsCancellationRequested || MediaPath != path) return;
            Comfy = metadata is { HasAny: true } ? metadata : null;
        }
        catch (OperationCanceledException)
        {
            // Otro clip, vaciado o cierre. No es un error.
        }
    }

    #endregion

    #region Ping-pong (loop ida y vuelta) — orquestación

    /// <summary>
    /// El ⇄ del sector y la tecla P. Solo para video: una imagen no tiene zona que invertir.
    ///
    /// Una zona de más de 30 s se RECHAZA acá mismo: el toggle queda apagado y el sector dice por
    /// qué. Se eligió rechazar y NO recortar la zona a 30 s: recortar reproduciría un tramo
    /// distinto del que muestran los markers, y el usuario no tendría cómo saberlo mirando la
    /// timeline. Rechazar es explícito, y moviendo un marker lo resolvés en un segundo.
    /// </summary>
    public void TogglePingPong()
    {
        // Apagar se permite SIEMPRE: un .mboard editado a mano podría traerlo prendido en un
        // audio, y el pedido tiene que poder sacarse.
        if (PingPong)
        {
            PingPong = false;
            return;
        }

        // Solo video: el generado es mudo (-an), en un audio sería convertirlo en silencio.
        if (!MediaKinds.SupportsPingPong(Kind)) return;

        // Sin ffmpeg no se prende: sería un pedido que nunca va a cumplirse. (Un board que YA lo
        // trae prendido de otra máquina lo conserva: ver PingPongStatus.Unavailable.)
        if (!PingPongRenderer.IsAvailable)
        {
            PingPongStatus = PingPongStatus.Unavailable;
            return;
        }

        if (DurationMs > 0 && Refusal(ZoneForPingPong()) is { } refusal)
        {
            PingPongStatus = refusal;
            return;
        }

        PingPong = true;
    }

    private (double Start, double End) ZoneForPingPong() =>
        PingPongMath.EffectiveZone(LoopStartMs, LoopEndMs, DurationMs);

    private static PingPongStatus? Refusal((double Start, double End) zone) =>
        PingPongMath.Check(zone.Start, zone.End) switch
        {
            PingPongMath.ZoneCheck.TooLong => PingPongStatus.TooLong,
            PingPongMath.ZoneCheck.TooShort => PingPongStatus.TooShort,
            _ => null,
        };

    partial void OnPingPongChanged(bool value)
    {
        CancelRunOnce();
        if (value)
        {
            // Ida y vuelta es un MODO del loop: sin loop no hay zona que invertir. Prenderlo
            // prende el LOOP; apagar el LOOP lo apaga (ver OnLoopEnabledChanged). Así el botón
            // LOOP nunca miente sobre lo que está pasando.
            if (!LoopEnabled) LoopEnabled = true;
            PingPongError = null;
            RequestPingPong(debounce: false);
            return;
        }

        CancelPingPong();
        PingPongStatus = PingPongStatus.Off;
        PingPongError = null;
        if (_playbackPath is not null) LeavePingPong();
    }

    partial void OnLoopEnabledChanged(bool value)
    {
        CancelRunOnce();
        if (!value && PingPong) PingPong = false;
    }

    // Mover un marker cambia la zona → hay que regenerar. Con espera: ver PingPongDebounceMs.
    partial void OnLoopStartMsChanged(double value) => OnZoneChanged();

    partial void OnLoopEndMsChanged(double value) => OnZoneChanged();

    private void OnZoneChanged()
    {
        // Mover un marker cancela la corrida (salvo la zona por defecto que pone el Tick al
        // conocer la duración: eso no es el usuario, ver _settingDefaultZone).
        if (!_settingDefaultZone) CancelRunOnce();
        if (PingPong) RequestPingPong(debounce: true);
        // Un rechazo ("Zona > 30 s") explica el ÚLTIMO intento. Si el usuario ya movió los
        // markers para arreglarlo, el cartel quedaría acusando a una zona que ya no existe.
        else if (PingPongStatus is PingPongStatus.TooLong or PingPongStatus.TooShort) PingPongStatus = PingPongStatus.Off;
    }

    private void CancelPingPong()
    {
        if (_ppCts is null) return;
        _ppCts.Cancel();
        _ppCts.Dispose();
        _ppCts = null;
    }

    /// <summary>
    /// Pide (re)generar el archivo ida y vuelta para la zona ACTUAL. Cancela cualquier pedido
    /// anterior — incluida una generación a medias, cuyo ffmpeg se mata.
    ///
    /// Mientras genera, el sector sigue reproduciendo lo que tenía: el ORIGINAL (al prender, al
    /// abrir un board) o el generado VIEJO (al mover un marker). Se eligió seguir mostrando algo
    /// en vez de un "Preparando…" en negro: la generación tarda 0,5–2 s, y un sector que se
    /// apaga cada vez que tocás un marker se lee como que la app se rompió. El estado
    /// "Preparando…" va en el transporte (WPF puro): encima del video no se vería, el VideoView
    /// es un HWND y le gana a cualquier cosa de WPF (airspace).
    /// </summary>
    private void RequestPingPong(bool debounce)
    {
        if (!PingPong || !MediaKinds.SupportsPingPong(Kind) || MediaPath is null) return;

        if (!PingPongRenderer.IsAvailable)
        {
            PingPongStatus = PingPongStatus.Unavailable;
            return;
        }

        CancelPingPong();

        // Sin duración no hay zona efectiva. El Tick lo vuelve a pedir cuando VLC la informa.
        if (DurationMs <= 0)
        {
            PingPongStatus = PingPongStatus.Preparing;
            return;
        }

        _ppCts = new CancellationTokenSource();
        _ = RunPingPongAsync(debounce ? PingPongDebounceMs : 0, _ppCts.Token);
    }

    /// <summary>
    /// ⚠ Corre en el hilo de UI (lo llaman los setters y el Tick): los await vuelven al
    /// Dispatcher por su SynchronizationContext, así que todo lo que toca al nodo y a VLC sigue
    /// en el hilo de UI. Lo único que corre afuera es ffmpeg, en su propio proceso.
    /// </summary>
    private async Task RunPingPongAsync(int delayMs, CancellationToken ct)
    {
        var source = MediaPath!;
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            if (!PingPong || MediaPath != source || DurationMs <= 0) return;

            var zone = ZoneForPingPong();

            // La zona se valida DESPUÉS de la espera y no en cada movimiento del marker: un
            // arrastre que pasa un instante por 31 s y vuelve no tiene que apagar nada.
            if (Refusal(zone) is { } refusal)
            {
                PingPong = false;           // apaga y vuelve al original (OnPingPongChanged)...
                PingPongStatus = refusal;   // ...y deja dicho por qué, DESPUÉS del Off que pone eso.
                return;
            }

            var key = PingPongMath.CacheKey(source, File.GetLastWriteTimeUtc(source), zone.Start, zone.End);
            if (_playbackPath is not null && key == _ppKey)
            {
                PingPongStatus = PingPongStatus.Active;   // el marker volvió a donde estaba
                return;
            }

            PingPongStatus = PingPongStatus.Preparing;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var file = await PingPongRenderer.GetOrCreateAsync(source, zone.Start, zone.End, ct);

            // El mundo pudo cambiar mientras ffmpeg trabajaba (otro marker, otro clip, apagado).
            if (ct.IsCancellationRequested || !PingPong || MediaPath != source)
            {
                PingPongRenderer.DeleteWhenUnused(file);
                return;
            }

            DiagLog.Write($"pingpong ready {file} {clock.ElapsedMilliseconds}ms zona={zone.Start:0}-{zone.End:0}");

            PingPongRenderer.Acquire(file);
            var previous = _playbackPath;
            _ppKey = key;
            _ppStartMs = zone.Start;
            _ppEndMs = zone.End;
            SwitchPlayback(file, 0);
            if (previous is not null) PingPongRenderer.Release(previous);
            PingPongStatus = PingPongStatus.Active;
        }
        catch (OperationCanceledException)
        {
            // Un pedido más nuevo lo reemplazó, o el sector se descargó. No es un error.
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;

            // Una falla de ffmpeg NUNCA voltea la app: se asienta el porqué y el sector vuelve
            // al original (si seguía sonando un generado VIEJO, su zona ya no es la de los
            // markers). El pedido se CONSERVA: mover un marker o re-prender lo reintenta.
            PingPongRenderer.LogFailure(source, ex);
            if (MediaPath != source || !PingPong) return;
            if (_playbackPath is not null) LeavePingPong();
            PingPongError = ex.Message;
            PingPongStatus = PingPongStatus.Error;
        }
    }

    /// <summary>Vuelve al original desde el punto (original) donde iba el ping-pong.</summary>
    private void LeavePingPong()
    {
        var generated = _playbackPath!;
        _ppKey = null;
        SwitchPlayback(null, PositionMs);
        PingPongRenderer.Release(generated);
    }

    /// <summary>
    /// Cambia QUÉ archivo reproduce VLC (original ↔ generado) sin tocar nada del modelo: el
    /// clip, los markers, el volumen y la duración son los mismos.
    ///
    /// Va por el MISMO camino seguro que una carga, y por eso no hay nada nuevo que pueda fallar:
    ///  · player NUEVO con un Media NUEVO pendiente (bug 5: nada de reusar un Media con
    ///    <c>:start-time</c>; bug 4: un player no cambia de ventana en caliente);
    ///  · el viejo se desengancha (<c>Player = null</c>) ANTES de entregarlo a
    ///    <see cref="VlcEngine.Release"/>, que lo detiene en otro hilo;
    ///  · el Play() del nuevo lo dispara la VISTA (StartWhenSurfaceReady) con la superficie viva
    ///    y DESPUÉS de <see cref="VlcEngine.WhenReleased"/> — si no, el vout del player viejo
    ///    todavía tendría el HWND y VLC abriría su ventana propia (bugs 1 y 6).
    /// Cuesta lo mismo que un re-montaje: un clip que se reabre. Pasa una vez al prender, una
    /// al apagar y una por cada zona nueva.
    /// </summary>
    private void SwitchPlayback(string? generated, double startPlayMs)
    {
        if (MediaPath is not { } original) return;

        // Cambiar de archivo (original <-> generado) es un re-montaje: la corrida sincronizada ya
        // no tiene sentido para este sector, sale del modo.
        CancelRunOnce();

        _pending?.Dispose();
        _pending = null;

        var old = Player;
        Player = null;
        if (old is not null) VlcEngine.Release(old);

        _playbackPath = generated;
        _ppLengthMs = 0;
        PlaysPingPongFile = generated is not null;
        DiagLog.Write($"pingpong switch {generated ?? "original"} desde={startPlayMs:0}");

        var player = new MediaPlayer(VlcEngine.Instance) { EnableMouseInput = false, EnableKeyInput = false };
        _pending = NewMediaAt(generated ?? original, startPlayMs);
        SetPlayPosition(startPlayMs);
        Reanchor(startPlayMs);

        Player = player;
        IsPlaying = false;
        ApplyRate();
    }

    #endregion

    public void Dispose() => Unload();
}
