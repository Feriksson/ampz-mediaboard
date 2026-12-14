using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AmpzMediaBoard.Board;
using AmpzMediaBoard.Layout;
using AmpzMediaBoard.Media;
using AmpzMediaBoard.Media.Comfy;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace AmpzMediaBoard.Controls;

/// <summary>
/// La vista de UN sector. Su DataContext es siempre un <see cref="SectorNode"/>.
///
/// Todo lo que toca al <c>VideoView</c> vive acá adentro y en ningún otro lado: es la CAPA DE
/// RENDER, deliberadamente aislada. Hoy usa el VideoView estándar de LibVLCSharp (rápido de
/// poner a andar, pero hostea un HWND → puede parpadear al arrastrar los splitters y puede
/// tragarse los eventos de drop). Si eso molesta, se migra a custom rendering (VLC escribiendo
/// frames a un WriteableBitmap) tocando ESTE archivo y ninguno más.
/// </summary>
public partial class SectorView : UserControl
{
    /// <summary>
    /// Formato del arrastre ENTRE sectores. Solo marca "esto es un movimiento de media"; el nodo
    /// de origen viaja por <see cref="_dragSource"/>.
    ///
    /// ¿Por qué no meter el nodo adentro del DataObject? Porque el DataObject de WPF está pensado
    /// para cruzar procesos y envuelve lo que le metas en COM; con objetos vivos y no
    /// serializables (y SectorNode arrastra un MediaPlayer nativo) eso es pedir problemas. Como
    /// el arrastre nunca sale de esta ventana, un campo estático es más simple y no puede fallar.
    /// </summary>
    private const string SectorMediaFormat = "AmpzMediaBoard.SectorMedia";

    private static SectorNode? _dragSource;

    private Point _dragOrigin;
    private bool _dragArmed;

    private SectorNode? _node;

    /// <summary>
    /// La superficie de video está escondida porque el usuario está arrastrando un divisor.
    /// Vive acá (en la CAPA DE RENDER) y no en el nodo, porque es puramente visual.
    /// </summary>
    private bool _frozen;

    private BoardViewModel? _board;

    /// <summary>
    /// Lo inyecta <c>BoardView</c> al crear la vista. Es quien sabe partir y cerrar sectores, y
    /// dice si el sector vive en el PANEL FIJADO (<see cref="BoardViewModel.IsDock"/>): la
    /// cabecera cambia según eso. ⚠ Se asigna DESPUÉS del DataContext (orden del inicializador
    /// en BoardView.Build), por eso re-sincroniza la cabecera al llegar.
    /// </summary>
    public BoardViewModel? Board
    {
        get => _board;
        set
        {
            if (_board is not null) _board.PropertyChanged -= OnBoardChanged;
            _board = value;
            if (_board is not null) _board.PropertyChanged += OnBoardChanged;
            SyncHeader();
            SyncExpand();
        }
    }

    private void OnBoardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BoardViewModel.Expanded)) SyncExpand();
    }

    /// <summary>
    /// El ⤢ según la expansión del board: ⤢ "Expandir (F)" o ⇲ apretado "Restaurar (F / Esc)".
    /// Cabecera pura, WPF: la expansión en sí la hace BoardView sin tocar el VideoView.
    /// </summary>
    private void SyncExpand()
    {
        var expanded = _node is not null && ReferenceEquals(_board?.Expanded, _node);
        // Un board de UN sector no tiene nada que expandir. Cambiar la forma del árbol reconstruye
        // las vistas (Board se re-asigna), así que esto se re-evalúa solo al partir o cerrar.
        ExpandButton.Visibility = _board?.Root is SplitNode ? Visibility.Visible : Visibility.Collapsed;
        ExpandButton.Content = expanded ? "⇲" : "⤢";
        ExpandButton.ToolTip = expanded ? "Restaurar (F / Esc)" : "Expandir (F)";
        System.Windows.Automation.AutomationProperties.SetName(ExpandButton, expanded ? "Restaurar sector" : "Expandir sector");
        ExpandButton.Background = expanded ? PinnedFill : Brushes.Transparent;
        ExpandButton.SetResourceReference(ForegroundProperty, expanded ? "AccentBrush" : "DimTextBrush");
    }

    public SectorView()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;

        SplitVerticalButton.Click += (_, _) => Split(SplitOrientation.Horizontal);
        SplitHorizontalButton.Click += (_, _) => Split(SplitOrientation.Vertical);
        ClearButton.Click += (_, _) => _node?.Unload();
        CopyPathButton.Click += (_, _) => CopyPathToClipboard();
        CloseButton.Click += (_, _) => { if (_node is not null) Board?.Close(_node); };
        PinButton.Click += (_, _) => { if (_node is not null) Board?.RequestPin(_node); };
        ExpandButton.Click += (_, _) => { if (_node is not null) Board?.ToggleExpand(_node); };
        PlayButton.Click += (_, _) => _node?.TogglePlay();
        BrowseButton.Click += (_, _) => BrowseForMedia();
        RelinkButton.Click += (_, _) => BrowseForMedia();
        // El botón solo PIDE: el modelo decide (puede rechazar) y el "apretado" vuelve por binding.
        PingPongButton.Click += (_, _) => _node?.TogglePingPong();
        // ✨: el siguiente efecto del ciclo. El cambio vuelve por OnNodeChanged, que lo reproduce.
        PhotoEffectButton.Click += (_, _) => { if (_node is not null) _node.PhotoEffect = PhotoEffects.Next(_node.PhotoEffect); };

        // Nota del sector: 📝 o click en la tira = editar. Ver la región "Nota del sector".
        NoteButton.Click += (_, _) => { if (_editingNote) CommitNoteEdit(); else BeginNoteEdit(); };
        ComfyButton.Click += (_, _) =>
        {
            if (_node is { MediaPath: { } path, Comfy: { } comfy })
                AmpzMediaBoard.Controls.Comfy.ComfyInspectorWindow.ShowFor(Window.GetWindow(this), path, comfy);
        };
        NoteRow.MouseLeftButtonDown += OnInfoStripMouseDown;
        NoteBox.KeyDown += OnNoteBoxKeyDown;
        NoteBox.LostKeyboardFocus += (_, _) => { if (_editingNote) CommitNoteEdit(); };

        // Los transforms del efecto de foto son NUESTROS (ninguno bindeado): se crean una vez y
        // se animan con BeginAnimation. Ver PlayPhotoEffect.
        Still.RenderTransform = _stillScale;

        // Disparador del efecto: la foto se VUELVE visible. Cubre de una sola vez "la pestaña se
        // activó" (BoardView colapsada → visible, también desde el slideshow), "se cargó una
        // imagen" (SyncRender la muestra) y "volvió a verse" (el resto de una expansión). Al
        // esconderse se suelta la animación: un Ken Burns de una pestaña de fondo no tiene a quién
        // mostrarle nada, y así al volver arranca de cero.
        Still.IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) PlayPhotoEffect();
            else ResetPhotoEffect();
        };

        Timeline.SeekRequested += (_, ms) => _node?.SeekTo(ms);
        TrackZoomChip.Click += (_, _) => _node?.ResetTrackZoom();
        ImageZoomChip.Click += (_, _) => _node?.ResetImageZoom();

        // Zoom de la imagen: rueda = acercar alrededor del cursor, arrastre = paneo (solo con zoom).
        // Ver la región "Zoom de la imagen".
        StillZoomHost.RenderTransform = _photoZoom;
        StillZoomHost.SizeChanged += (_, _) => ApplyPhotoZoom();
        MediaArea.MouseWheel += OnMediaWheel;
        MediaArea.MouseLeftButtonDown += OnMediaPanDown;
        MediaArea.MouseMove += OnMediaPanMove;
        MediaArea.MouseLeftButtonUp += OnMediaPanUp;
        MediaArea.LostMouseCapture += (_, _) => EndPan();

        // Shift+click en el silencio = SOLO (ver BoardViewModel.Solo). Se intercepta en el
        // Preview y se marca Handled para que el ToggleButton NUNCA vea el click: si lo viera,
        // primero invertiría el mute de ESTE sector (por el binding TwoWay) y el solo tendría
        // que pelearse con ese toggle — según el orden, el sector quedaba silenciado justo al
        // pedir escucharlo a él solo. El click normal (sin Shift) sigue siendo el toggle de siempre.
        MuteButton.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || _node is null) return;
            e.Handled = true;
            Board?.RequestSolo(_node);
        };

        // Doble click en el sector = copiar el path al portapapeles. Ver OnSectorDoubleClick.
        MouseDoubleClick += OnSectorDoubleClick;

        // PreviewMouseDown (no MouseDown): el evento tiene que llegarnos ANTES de que un botón
        // de la cabecera lo consuma, así hacer click en "partir" también selecciona el sector.
        PreviewMouseDown += (_, _) => { if (_node is not null) Board?.Select(_node); };

        // El VideoView crea su ventana nativa al cargarse. Recién ahí el MediaPlayer tiene a
        // dónde dibujar, así que este es el momento correcto para arrancar un clip pendiente
        // (el caso del board restaurado desde disco: el clip se preparó antes de que la vista
        // existiera).
        Video.Loaded += (_, _) => StartWhenSurfaceReady();

        // Y también cuando la superficie se VUELVE visible: un board abierto en una pestaña de
        // segundo plano (o un sector congelado por un arrastre) tiene sus clips pendientes
        // esperando justo este momento. Ver StartWhenSurfaceReady.
        Video.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) StartWhenSurfaceReady(); };

        // Lo mismo para un AUDIO, cuya "superficie" es la tarjeta de ícono + nombre (el VideoView
        // queda colapsado). Sin esto, un audio en una pestaña de fondo no arrancaría nunca al
        // activarla: el IsVisibleChanged del VideoView no dispara si el VideoView está colapsado.
        AudioCard.Loaded += (_, _) => StartWhenSurfaceReady();
        AudioCard.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) StartWhenSurfaceReady(); };

        // La cabecera ARMA el arrastre, pero el movimiento se escucha en el SECTOR ENTERO.
        // ⚠ No es un detalle: WPF no captura el mouse al apretar, así que los eventos de
        // movimiento solo llegan al elemento que está DEBAJO del cursor. La cabecera mide ~24px
        // de alto; si escucháramos solo ahí, salirse de esos 24px antes de superar el umbral
        // de arrastre dejaba el drag sin arrancar nunca, sin ningún error visible.
        Header.PreviewMouseLeftButtonDown += OnHeaderMouseDown;
        PreviewMouseMove += OnHeaderMouseMove;
        PreviewMouseLeftButtonUp += (_, _) => _dragArmed = false;

        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnDrop;
    }

    #region Arrastre del media entre sectores

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Un click sobre los botones de la cabecera (partir, desvincular, cerrar) NO arma un
        // arrastre: si lo hiciera, el más mínimo temblor del mouse convertiría "cerrar sector"
        // en "mover el clip a otro lado".
        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is not null)
        {
            DragLog($"click en un boton de la cabecera de '{_node?.Title}': NO se arma arrastre");
            return;
        }

        _dragOrigin = e.GetPosition(this);
        _dragArmed = true;
        DragLog($"ARMADO el arrastre en la cabecera de '{_node?.Title}' (tiene media: {_node?.HasMedia}, ausente: {_node?.IsMissing})");
    }

    private void OnHeaderMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        if (_node is null || (!_node.HasMedia && !_node.IsMissing)) return;

        // Se espera a superar el umbral del sistema antes de arrancar el arrastre. Sin esto,
        // cualquier click con un pixel de movimiento se convierte en un drag y la cabecera se
        // vuelve imposible de clickear.
        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _dragArmed = false;
        _dragSource = _node;

        try
        {
            DragLog($"DoDragDrop ARRANCA desde '{_node.Title}'");
            var result = DragDrop.DoDragDrop(this, new DataObject(SectorMediaFormat, "sector"), DragDropEffects.Move);
            DragLog($"DoDragDrop TERMINA con efecto = {result}");
        }
        finally
        {
            // DoDragDrop es BLOQUEANTE: recién vuelve cuando el usuario soltó o canceló con Esc.
            // El finally garantiza que el origen se limpie incluso si el drop tiró una excepción,
            // porque un _dragSource colgado haría que el próximo arrastre mueva el clip equivocado.
            _dragSource = null;
        }
    }

    /// <summary>
    /// Instrumentación del arrastre entre sectores: poniéndola en <c>true</c> escribe la
    /// secuencia real de eventos a `ampz-drag.log`, junto al exe.
    ///
    /// Queda APAGADA pero presente a propósito. El drag&amp;drop de WPF conviviendo con el HWND
    /// del VideoView no se diagnostica con teoría — o ves la secuencia (armado → DoDragDrop →
    /// DragOver aceptado/rechazado → drop), o adivinás. Reescribirla cada vez que haga falta es
    /// perder media hora; dejarla prendida es ensuciar el disco del usuario para siempre.
    /// </summary>
    private static readonly bool DragDiagnostics = false;

    private static string _lastDragState = string.Empty;

    private static void DragLog(string message)
    {
        if (!DragDiagnostics) return;
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "ampz-drag.log"),
                $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch
        {
            // Un log que falla jamás puede voltear la app.
        }
    }

    /// <summary>DragOver dispara decenas de veces por segundo: solo se loguea cuando el estado CAMBIA.</summary>
    private static void DragLogState(string state)
    {
        if (state == _lastDragState) return;
        _lastDragState = state;
        DragLog(state);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    #endregion

    private void Split(SplitOrientation orientation)
    {
        if (_node is not null) Board?.Split(_node, orientation);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_node is not null) _node.PropertyChanged -= OnNodeChanged;
        // Una edición a medias era de la nota del nodo VIEJO: se descarta, no se le pega al nuevo.
        if (_editingNote) EndNoteEdit();

        _node = DataContext as SectorNode;

        if (_node is not null) _node.PropertyChanged += OnNodeChanged;

        SyncRender();
        SyncTimeLabel();
        SyncPingPong();
        SyncExpand();
        SyncPhotoEffect();
        SyncZoomChips();
        SyncNote();
        SyncComfy();
        SyncComfyFields();
        // Vista nueva sobre un nodo con zoom (Rebuild al partir/cerrar otro sector): re-aplicarlo.
        QueueImageZoom();
    }

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SectorNode.Player):
            case nameof(SectorNode.MissingPath):
                SyncRender();
                break;
            // El tipo decide también el ⇄ (escondido para audio): por eso además SyncPingPong.
            case nameof(SectorNode.Kind):
                SyncRender();
                SyncPingPong();
                break;
            case nameof(SectorNode.PositionMs):
            case nameof(SectorNode.DurationMs):
                SyncTimeLabel();
                break;
            case nameof(SectorNode.TrackZoom):
                SyncZoomChips();
                break;
            case nameof(SectorNode.Note):
                SyncNote();
                break;
            case nameof(SectorNode.Comfy):
                SyncComfy();
                SyncComfyFields();
                break;
            case nameof(SectorNode.ImageZoom):
            case nameof(SectorNode.ImageCenterX):
            case nameof(SectorNode.ImageCenterY):
                QueueImageZoom();
                break;
            case nameof(SectorNode.PingPong):
            case nameof(SectorNode.PingPongStatus):
            case nameof(SectorNode.PingPongError):
            case nameof(SectorNode.PlaysPingPongFile):
                SyncPingPong();
                break;
            // Cambiar el efecto lo reproduce en el acto (es la vista previa del ✨). Una imagen
            // NUEVA en una foto ya visible (reemplazar imagen por imagen) no cambia la visibilidad:
            // se dispara acá también.
            case nameof(SectorNode.PhotoEffect):
            case nameof(SectorNode.ImageSource):
                SyncPhotoEffect();
                if (Still.IsVisible) PlayPhotoEffect();
                QueueImageZoom();
                break;
        }
    }

    /// <summary>
    /// Decide qué superficie se ve (video / imagen / estado vacío) y le engancha el reproductor
    /// al VideoView.
    ///
    /// ⚠ El orden importa: el <c>MediaPlayer</c> se DESENGANCHA del VideoView ANTES de que el
    /// sector lo libere. <c>SectorNode.Unload()</c> pone Player en null (lo que dispara esto)
    /// y recién después llama a Dispose(); si el VideoView siguiera apuntando al player mientras
    /// se destruye, el hilo de render de VLC escribiría sobre una ventana que ya no existe.
    /// </summary>
    private void SyncRender()
    {
        var kind = _node?.Kind ?? MediaKind.None;

        // ⚠ El VideoView recibe el player SOLO si es video. Un audio corre sin superficie (con
        // ":no-video", ver SectorNode.NewMediaAt): engancharlo a un VideoView colapsado no aporta
        // nada y le daría a VLC un HWND escondido, justo lo que el bug 1 enseña a no hacer.
        // (Load pone Kind ANTES que Player, así que al llegar el player nuevo el tipo ya está.)
        Video.MediaPlayer = kind == MediaKind.Video ? _node?.Player : null;
        // El crop del zoom es del PLAYER (no del VideoView): uno nuevo (Remount, ping-pong) arranca
        // sin recorte y hay que volver a ponérselo cuando tenga vout. Ver HookVideoCrop.
        HookVideoCrop(Video.MediaPlayer);

        var missing = _node?.MissingPath;

        // ⚠ El congelado entra en la MISMA expresión que decide la visibilidad, no como una
        // asignación aparte: SyncRender puede dispararse en medio de un arrastre (un tick que
        // cambia MissingPath, por ejemplo) y devolvería el video a la pantalla justo cuando lo
        // estamos escondiendo. Que la condición sea una sola hace imposible esa carrera.
        Video.Visibility = kind == MediaKind.Video && !_frozen ? Visibility.Visible : Visibility.Collapsed;
        FreezeVeil.Visibility = kind == MediaKind.Video && _frozen ? Visibility.Visible : Visibility.Collapsed;
        Still.Visibility = kind == MediaKind.Image ? Visibility.Visible : Visibility.Collapsed;
        AudioCard.Visibility = kind == MediaKind.Audio ? Visibility.Visible : Visibility.Collapsed;
        SyncPhotoEffect();

        // "Vacío" y "falta el archivo" son estados DISTINTOS y se ven distinto: uno te invita a
        // soltar algo, el otro te dice qué se perdió y cómo recuperarlo.
        MissingHint.Visibility = missing is not null ? Visibility.Visible : Visibility.Collapsed;

        // El asa y el cursor de "movible" solo aparecen si hay algo que mover.
        var movable = kind != MediaKind.None || missing is not null;
        DragGrip.Visibility = movable ? Visibility.Visible : Visibility.Collapsed;

        // Copiar el path solo tiene sentido si hay un path. Se COLAPSA en vez de deshabilitarse
        // para que los botones no bailen de posición: el StackPanel se corre igual, pero un botón
        // gris que no hace nada invita a clickearlo y no explica por qué no pasa nada.
        // ⚠ Se muestra TAMBIEN con el archivo ausente, y es el caso donde MAS sirve: es la ruta
        // que perdiste, y con ella en el portapapeles la pegás en el Explorer para ir a buscarla.
        CopyPathButton.Visibility = movable ? Visibility.Visible : Visibility.Collapsed;
        Header.Cursor = movable ? Cursors.SizeAll : Cursors.Arrow;
        SyncHeader();
        // Vaciar el sector (⏏) en plena edición la corta: ya no hay clip al que anotarle nada.
        if (_editingNote && !movable) EndNoteEdit();
        SyncNote();
        SyncComfyFields();
        EmptyHint.Visibility = kind == MediaKind.None && missing is null
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (missing is not null)
        {
            MissingName.Text = Path.GetFileName(missing);
            MissingFullPath.Text = Path.GetDirectoryName(missing) ?? missing;
        }

        StartWhenSurfaceReady();
    }

    /// <summary>
    /// La cabecera según DÓNDE vive el sector:
    ///  · en una pestaña: 📌 normal ("fijar"), solo si hay algo que fijar;
    ///  · en el panel fijado: 📌 APRETADO ("desfijar", siempre visible: aun vacío, sacarlo del
    ///    panel es la salida), y sin los botones de partir — el panel es una pila vertical que
    ///    se reparte sola, no un layout libre.
    /// No toca el video: es cabecera pura, WPF.
    /// </summary>
    private void SyncHeader()
    {
        var docked = _board?.IsDock == true;
        var movable = _node is { HasMedia: true } or { IsMissing: true };

        SplitVerticalButton.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;
        SplitHorizontalButton.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;

        PinButton.Visibility = docked || movable ? Visibility.Visible : Visibility.Collapsed;
        PinButton.ToolTip = docked
            ? "Desfijar: devolver el media a la pestaña activa"
            : "Fijar en el panel lateral: queda a la vista en todas las pestañas";
        System.Windows.Automation.AutomationProperties.SetName(PinButton, docked ? "Desfijar sector" : "Fijar sector");
        PinButton.Background = docked ? PinnedFill : Brushes.Transparent;
        PinButton.SetResourceReference(ForegroundProperty, docked ? "AccentBrush" : "DimTextBrush");
    }

    /// <summary>Fondo del 📌 "apretado": el acento, tenue, como el velo de drop.</summary>
    private static readonly Brush PinnedFill = CreatePinnedFill();

    private static Brush CreatePinnedFill()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x40, 0x4C, 0xC2, 0xFF));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Esconde o devuelve la superficie de video mientras dura un arrastre de splitter.
    ///
    /// Lo llama <c>BoardView</c> desde el DragStarted/DragCompleted del GridSplitter, en tándem
    /// con <c>SectorNode.Freeze/Thaw</c> (que pausa el clip). Acá pasa la otra mitad del arreglo:
    /// COLAPSAR el VideoView saca su ventana nativa del layout, así WPF deja de reposicionarla
    /// en cada píxel del arrastre — que es lo que trababa el board con varios videos corriendo.
    ///
    /// ⚠ Se colapsa y NO se pone en Hidden. Hidden sigue participando del layout: la ventana se
    /// seguiría midiendo y arreglando en cada movimiento, o sea que el costo que queremos evitar
    /// se pagaría igual. Collapsed la saca del cálculo.
    ///
    /// El velo solo se muestra si el sector tiene video: en uno vacío o con una imagen no hay
    /// nada que esconder, y taparlo sería avisar de algo que no está pasando.
    /// </summary>
    public void SetFrozen(bool frozen)
    {
        if (_frozen == frozen) return;
        _frozen = frozen;

        var isVideo = (_node?.Kind ?? MediaKind.None) == MediaKind.Video;

        Video.Visibility = isVideo && !frozen ? Visibility.Visible : Visibility.Collapsed;
        FreezeVeil.Visibility = isVideo && frozen ? Visibility.Visible : Visibility.Collapsed;

        // Un audio no tiene ventana que esconder (la tarjeta sigue a la vista), así que al
        // descongelar no hay IsVisibleChanged que dispare su arranque pendiente: se pide acá.
        if (!frozen && _node?.Kind == MediaKind.Audio) StartWhenSurfaceReady();
    }

    /// <summary>
    /// Doble click en el sector: copia el path al portapapeles. Es el mismo atajo que el botón
    /// &#x29C9; de la cabecera, pero sobre una superficie grande en vez de un botón de 22px.
    ///
    /// ⚠ Funciona TAMBIÉN sobre el área de video, y eso NO era lo esperado: esa área es un HWND
    /// hosteado, y el airspace es justamente el motivo por el que el asa de arrastre es la
    /// cabecera y no el video. La ventana nativa de VLC resulta que NO se queda con los mensajes
    /// de mouse, así que llegan a WPF igual.
    ///
    /// Esto está MEDIDO, no supuesto: `tools/test-doubleclick.ps1` manda un doble click de
    /// verdad sobre el centro del video y lee el portapapeles. Y antes de creerse el resultado
    /// comprueba que abajo del cursor haya video CORRIENDO (muestrea el pixel dos veces y exige
    /// que cambie) — sin eso, un video que no renderiza dejaría WPF pelado en ese punto y la
    /// prueba estaría midiendo cualquier cosa.
    ///
    /// Si algún día deja de andar sobre el video (otro módulo de salida de VLC, por ejemplo), la
    /// cabecera y la barra de transporte son WPF puro y siguen siendo la superficie garantizada
    /// — igual que el drop target de la cabecera. Y el botón &#x29C9; sigue estando siempre.
    ///
    /// Los controles interactivos quedan afuera: un doble click en "partir", en el volumen o en
    /// el riel de la timeline es el usuario operando ESE control, no pidiendo un path. Los
    /// botones ya marcan el evento como manejado y no llegarían acá, pero la verificación es
    /// explícita porque depender de ese detalle es depender de que nadie agregue un control que
    /// no lo haga.
    /// </summary>
    private void OnSectorDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            (InfoStrip.IsAncestorOf(source) ||
             FindAncestor<ButtonBase>(source) is not null ||
             FindAncestor<Slider>(source) is not null ||
             FindAncestor<LoopTimeline>(source) is not null))
            return;

        // Sin path no hay nada que copiar. Un sector vacío no hace NADA con el doble click: no
        // abre el diálogo de archivo ni inventa una acción — que aparezca un explorador porque
        // hiciste dos clicks de más es de esas cosas que nadie pidió.
        if ((_node?.MediaPath ?? _node?.MissingPath) is not { Length: > 0 }) return;

        CopyPathToClipboard();
        e.Handled = true;
    }

    /// <summary>
    /// Copia al portapapeles el path COMPLETO del archivo del sector.
    ///
    /// Es el camino de vuelta del Ctrl+V que ya existe (ver <c>MainWindow.PasteMediaPath</c>):
    /// si la app acepta que le peguen una ruta, tiene que saber devolverla — el sector es el
    /// único lugar donde esa ruta está escrita, y sacarla a ojo desde el título (que va trimado
    /// con puntos suspensivos) es imposible.
    ///
    /// ⚠ Va con <c>SetDataObject(..., copy: true)</c> y no con <c>SetText</c>. Sin ese "copy",
    /// lo copiado vive en la memoria de ESTE proceso y el portapapeles se VACÍA al cerrar la app:
    /// copiar el path, cerrar el board y pegarlo en el Explorer —que es el flujo obvio— no
    /// pegaría nada. El true le pide a Windows que se quede con el contenido.
    ///
    /// ⚠ El portapapeles de Windows es un recurso EXCLUSIVO y de un solo dueño: cualquier otra
    /// app que lo tenga abierto en ese instante hace fallar la llamada con
    /// <c>CLIPBRD_E_CANT_OPEN</c>. Es transitorio y no es culpa nuestra, pero una excepción sin
    /// atrapar acá voltea la app entera por un botón accesorio. Se traga en silencio, igual que
    /// el resto de la app (ver la convención de Load/Save).
    /// </summary>
    private void CopyPathToClipboard()
    {
        // El path del media, o el del archivo que se perdió: en el estado "ausente" el sector
        // conserva la ruta a propósito, y ahí copiarla es justo lo que te deja ir a buscarlo.
        if ((_node?.MediaPath ?? _node?.MissingPath) is not { Length: > 0 } path) return;

        try
        {
            Clipboard.SetDataObject(path, true);
            FlashCopyFeedback();
        }
        catch
        {
            // Portapapeles ocupado por otra app. No hay nada que hacer y no se pierde nada:
            // el usuario vuelve a apretar. Sin el visto, el botón ya está diciendo que falló.
        }
    }

    /// <summary>
    /// Confirma la copia cambiando el glifo por un visto durante un segundo.
    ///
    /// No es adorno: copiar al portapapeles es la acción SIN retorno visible por excelencia —
    /// la app se ve exactamente igual antes y después. Sin confirmación el usuario no sabe si
    /// el click prendió, y la duda se resuelve apretando de nuevo.
    /// </summary>
    private void FlashCopyFeedback()
    {
        CopyPathButton.Content = "✓";

        // El timer se apaga a sí mismo en el primer tick: es un disparo único, no un latido.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            CopyPathButton.Content = "⧉";
        };
        timer.Start();
    }

    /// <summary>Abre el diálogo de archivo para re-vincular un sector huérfano.</summary>
    /// <summary>
    /// Abre el diálogo de archivo para poner un clip en el sector.
    ///
    /// Es la alternativa al drag &amp; drop, y no es un capricho: arrastrar obliga a tener el
    /// Explorer abierto y acomodado al lado de la app. Con un path largo, uno de red, o uno que
    /// copiaste de otro lado, el diálogo gana — y su campo "Nombre" acepta que PEGUES el path
    /// completo y le des Enter.
    ///
    /// Lo usan dos entradas: el botón de la cabecera y el "Buscar el archivo…" del estado de
    /// archivo ausente.
    /// </summary>
    private void BrowseForMedia()
    {
        if (_node is null) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = _node.IsMissing ? "Buscar el archivo del sector" : "Elegir el media del sector",
            Filter = MediaKinds.DialogFilter,
            CheckFileExists = true,
        };

        // Arranca en la carpeta del clip que el sector tenía (o del que perdió): si el archivo se
        // movió dentro del mismo árbol, o si el próximo sale de la misma carpeta, ya estás cerca.
        var reference = _node.MediaPath ?? _node.MissingPath;
        if (reference is not null && Path.GetDirectoryName(reference) is { Length: > 0 } folder)
            dialog.InitialDirectory = folder;

        if (dialog.ShowDialog() != true) return;

        _node.Adopt(dialog.FileName);
        Board?.Select(_node);
    }

    /// <summary>
    /// Dispara la reproducción pendiente, pero SOLO cuando la superficie de video ya está viva.
    ///
    /// El diferido a prioridad Background no es paranoia: en este punto acabamos de poner el
    /// VideoView en Visible, y su ventana nativa se posiciona durante el layout. Arrancar el
    /// Play() en la misma vuelta lo agarraría con tamaño cero. Una vuelta después del layout,
    /// la superficie ya está donde tiene que estar.
    ///
    /// ⚠ "Cargada" NO alcanza: hace falta que esté VISIBLE. Una pestaña de segundo plano tiene
    /// su BoardView colapsada, y sus VideoView pueden estar cargados igual — arrancar ahí es
    /// darle a VLC una ventana escondida y de tamaño cero, y de paso poner a decodificar una
    /// pestaña que nadie mira. Se espera al IsVisibleChanged de cuando la pestaña se activa
    /// (enganchado en el constructor). Mismo invariante que el bug #1: Play() solo con una
    /// superficie de verdad.
    ///
    /// ⚠ Y hace falta que la ventana esté LIBRE: se espera a que terminen los Stop() en curso
    /// (<see cref="VlcEngine.WhenReleased"/>). Bug reportado: soltar un clip sobre un sector YA
    /// OCUPADO abría una ventana propia de VLC con el clip NUEVO, flotando fuera de la app. El
    /// player nuevo SÍ tenía el HWND bien puesto (medido con el DiagLog: la línea <c>play</c>
    /// muestra el mismo HWND que usaba el clip viejo). El problema es que libvlc lleva una lista
    /// de HWND "ocupados" por un vout, y si le das uno ocupado NO lo comparte: avisa "HWND is
    /// busy" y cae a su ventana top-level propia — el bug #1 por otra puerta. Y estaba ocupado
    /// porque desde el cierre rápido (VlcEngine.Release) el Stop() del player viejo corre en
    /// otro hilo y todavía no había soltado su vout cuando el nuevo arrancaba. Antes, el Stop
    /// sincrónico lo soltaba siempre primero.
    /// Se espera acá y no con un Stop sincrónico en Load: así la UI sigue sin bloquearse (el
    /// objetivo del cierre rápido), y cubre TODOS los caminos que recargan un sector sobre su
    /// propia ventana (soltar, elegir, pegar, intercambiar, fijar), no solo el drop.
    /// Se esperan TODAS las liberaciones y no solo la del player viejo de ESTE sector: son de
    /// 100-500ms y a lo sumo retrasan un arranque ese rato, pero cubren también que Windows
    /// reuse el valor numérico de un HWND destruido por un Rebuild mientras su vout se detiene.
    /// Con techo (<see cref="VlcEngine.ReleaseTimeout"/>): si VLC quedó trabado deteniendo un
    /// player, esperar más no lo destraba, y un sector que no arranca nunca es peor.
    /// Regresión: tools/test-replace.ps1.
    /// </summary>
    private void StartWhenSurfaceReady()
    {
        if (_node?.Player is null || !SurfaceReady()) return;

        var node = _node;
        // Action explícito: async void a propósito, para que una excepción de StartPending llegue
        // al Dispatcher como antes y no quede tragada en una Task que nadie mira.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(async () =>
        {
            // En bucle: mientras esperábamos pudo empezar OTRA liberación (un segundo drop
            // encima), y esa también puede estar ocupando la ventana.
            var deadline = Environment.TickCount64 + (long)VlcEngine.ReleaseTimeout.TotalMilliseconds;
            while (VlcEngine.WhenReleased() is { IsCompleted: false } released &&
                   Environment.TickCount64 < deadline)
            {
                DiagLog.Write($"playwait {node.Title}");
                var left = deadline - Environment.TickCount64;
                await Task.WhenAny(released, Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, left))));
            }

            // El sector pudo haber cambiado de contenido mientras esperábamos la vuelta del
            // Dispatcher (otro drop encima, o un cierre), o la pestaña pudo volver a segundo
            // plano. En cualquiera de los dos casos, no tocamos nada.
            if (ReferenceEquals(_node, node) && SurfaceReady()) node.StartPending();
        }));
    }

    /// <summary>
    /// ¿Hay dónde arrancar? Video: el VideoView cargado y VISIBLE (bug 1). Audio: no hay HWND (el
    /// VideoView queda colapsado y VLC corre con ":no-video"), así que la "superficie" es la
    /// tarjeta de ícono + nombre: visible = pestaña activa, no tapado por una expansión. Mismo
    /// invariante de fondo: nada decodifica en una pestaña que nadie mira. Y no congelado: durante
    /// un arrastre de divisor la tarjeta sigue a la vista, pero arrancar ahí sería saltearse la
    /// pausa del congelado (SetFrozen lo pide al soltar).
    /// </summary>
    private bool SurfaceReady() => _node?.Kind == MediaKind.Audio
        ? AudioCard.IsLoaded && AudioCard.IsVisible && !_frozen
        : Video.IsLoaded && Video.IsVisible;

    private const string MuteTip = "Silenciar · Shift+click: dejar solo este";
    private const string VolumeTip = "Volumen de este sector (el volumen general del board lo escala)";
    private const string SilentPingPongTip =
        "Sin sonido en ida y vuelta: el archivo generado no tiene audio. " +
        "Tu silencio y tu volumen se conservan para cuando lo apagues.";

    /// <summary>
    /// El ⇄ y su estado. WPF puro: no toca el video (la capa de render sigue siendo lo de arriba).
    ///
    /// · Sin ffmpeg el botón se DESHABILITA con el porqué en el tooltip (ShowOnDisabled) — salvo
    ///   que el sector ya lo traiga prendido de un board hecho en otra máquina: ahí tiene que
    ///   poder apagarse.
    /// · Cada estado que no es "activo" se escribe al lado del reloj, en ámbar si es un problema.
    /// · En ping-pong el sector está MUDO (el generado no tiene audio). El silencio y el volumen
    ///   NO se tocan —son del usuario y vuelven al apagarlo—: se atenúan y el tooltip explica.
    ///   Siguen operables a propósito: el Shift+click (solo) y ajustar el nivel para después
    ///   tienen sentido igual.
    /// </summary>
    private void SyncPingPong()
    {
        var node = _node;
        var available = PingPongRenderer.IsAvailable;

        // Audio: el ⇄ no existe (el generado es mudo). Se ESCONDE en vez de deshabilitarse: no es
        // "no disponible ahora", es que no aplica. Salvo que venga prendido (un .mboard editado a
        // mano): ahí se muestra para poder apagarlo.
        PingPongButton.Visibility = node is null || MediaKinds.SupportsPingPong(node.Kind) || node.PingPong
            ? Visibility.Visible
            : Visibility.Collapsed;
        PingPongButton.IsEnabled = node is not null && (available || node.PingPong);
        PingPongButton.ToolTip = available
            ? "Loop ida y vuelta (sin sonido) · P"
            : "Loop ida y vuelta no disponible: esta instalación no trae ffmpeg";

        (string? text, string brush, string? tip) state = node?.PingPongStatus switch
        {
            PingPongStatus.Preparing => ("Preparando…", "HintBrush",
                "Generando el archivo ida y vuelta. Mientras tanto sigue el loop de siempre."),
            PingPongStatus.Unavailable => ("Sin ffmpeg", "WarnBrush",
                "Esta instalación no trae ffmpeg. El pedido queda guardado en el board, pero se reproduce el loop de siempre."),
            PingPongStatus.TooLong => ("Zona > 30 s", "WarnBrush",
                "Ida y vuelta admite zonas de hasta 30 segundos. Acercá los markers y volvé a prenderlo."),
            PingPongStatus.TooShort => ("Zona muy corta", "WarnBrush",
                "La zona es demasiado corta para ida y vuelta."),
            PingPongStatus.Error => ("Error ⇄", "WarnBrush",
                $"No se pudo generar el ida y vuelta: {node?.PingPongError}\nEl detalle quedó en ampz-crash.log. Mové un marker o volvé a prenderlo para reintentar."),
            _ => (null, "HintBrush", null),
        };

        PingPongState.Text = state.text ?? string.Empty;
        PingPongState.ToolTip = state.tip;
        PingPongState.SetResourceReference(TextBlock.ForegroundProperty, state.brush);
        PingPongState.Visibility = state.text is null ? Visibility.Collapsed : Visibility.Visible;

        var silent = node?.PlaysPingPongFile == true;
        MuteButton.Opacity = VolumeSlider.Opacity = silent ? 0.4 : 1;
        MuteButton.ToolTip = silent ? SilentPingPongTip : MuteTip;
        VolumeSlider.ToolTip = silent ? SilentPingPongTip : VolumeTip;
    }

    #region Metadata de ComfyUI (ⓘ)

    /// <summary>El ⓘ aparece solo si el archivo trae grafos de ComfyUI. Cabecera pura, WPF.</summary>
    private void SyncComfy()
    {
        ComfyButton.Visibility = _node?.Comfy is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Lo más ancho que ocupa UN campo en la tira antes de recortarse con "…" (un prompt entero no entra).</summary>
    private const double ComfyFieldMaxWidth = 260;

    /// <summary>Cuántos campos se mostraron la última vez: la tira se colapsa si no hay nota ni campos.</summary>
    private int _comfyFieldCount;

    /// <summary>
    /// Rearma los "label: valor" de los campos FIJADOS (lista del documento, <see cref="ComfyFieldPicks"/>)
    /// que el grafo Prompt de ESTA media tiene. Los que no tiene no se muestran; sin metadata, nada. Se
    /// parsea el Prompt en el hilo de UI: son decenas de KB y solo corre al cambiar la lista o el clip
    /// (nunca en el tick).
    /// </summary>
    private void SyncComfyFields()
    {
        var fields = _node is { Comfy.Prompt: { } prompt }
            ? ComfyFields.Resolve(prompt, ComfyFieldPicks.Current)
            : [];

        ComfyFieldsPanel.Children.Clear();
        foreach (var field in fields)
        {
            var text = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(0, 0, 12, 0),
                MaxWidth = ComfyFieldMaxWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"{field.Key}\n{string.Join("\n", field.Values)}",
            };
            text.Inlines.Add(new System.Windows.Documents.Run(field.Label + ": ") { Foreground = (Brush)FindResource("DimTextBrush") });
            text.Inlines.Add(new System.Windows.Documents.Run(string.Join(" / ", field.Values)) { Foreground = (Brush)FindResource("TextBrush") });
            ComfyFieldsPanel.Children.Add(text);
        }

        _comfyFieldCount = fields.Count;
        ComfyFieldsPanel.Visibility = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncNote();   // decide si la tira entera se ve
    }

    /// <summary>
    /// Cambió la lista de campos fijados: rearma la tira de CADA sector bajo <paramref name="root"/>
    /// (pestañas —también las de fondo, que siguen en el árbol visual colapsadas— y panel). Recorre el
    /// árbol visual en vez de colgar cada vista de un evento estático, que las retendría vivas después de
    /// cada Rebuild (mismo motivo que <see cref="ReplayPhotoEffects"/>).
    /// </summary>
    public static void RefreshComfyFields(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is SectorView view)
            {
                view.SyncComfyFields();
                continue;
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) stack.Push(VisualTreeHelper.GetChild(current, i));
        }
    }

    #endregion

    #region Nota del sector (📝)

    /// <summary>La tira está mostrando la caja de edición de la nota.</summary>
    private bool _editingNote;

    /// <summary>La ventana a la que se le colgaron los "click afuera / irse a otra ventana" de la edición.</summary>
    private Window? _noteWindow;

    /// <summary>
    /// La tira de información según el nodo: visible SOLO si hay algo que mostrar (nota) o se está
    /// editando; colapsada, no ocupa ni un píxel. El 📝 aparece con un clip (presente o ausente) y
    /// queda "apretado" cuando ya hay nota. WPF puro, en su propia fila: nada encima del video.
    /// </summary>
    private void SyncNote()
    {
        var movable = _node is { HasMedia: true } or { IsMissing: true };
        var note = movable ? _node!.Note : null;

        NoteButton.Visibility = movable ? Visibility.Visible : Visibility.Collapsed;
        NoteButton.ToolTip = note is null ? "Agregar una nota al sector" : "Editar la nota del sector";
        NoteButton.Background = note is null ? Brushes.Transparent : PinnedFill;
        NoteButton.SetResourceReference(ForegroundProperty, note is null ? "DimTextBrush" : "AccentBrush");

        NoteText.Text = note ?? string.Empty;
        NoteText.ToolTip = note;
        NoteText.Visibility = _editingNote ? Visibility.Collapsed : Visibility.Visible;
        NoteBox.Visibility = _editingNote ? Visibility.Visible : Visibility.Collapsed;
        NoteRow.Visibility = _editingNote || note is not null ? Visibility.Visible : Visibility.Collapsed;

        InfoStrip.Visibility = movable && (_editingNote || note is not null || _comfyFieldCount > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Click en la tira (sobre la nota a la vista) = editarla, el mismo gesto que el 📝.</summary>
    private void OnInfoStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_editingNote) return;   // el click es de la caja: posicionar el cursor, seleccionar
        BeginNoteEdit();
        e.Handled = true;
    }

    /// <summary>
    /// Abre la caja con la nota actual. Mismo patrón que renombrar una pestaña (MainWindow): foco
    /// diferido (no prende sobre algo que todavía no terminó de hacerse visible) y confirmar con
    /// un click en CUALQUIER otro lado o al irse a otra ventana — ⚠ el LostKeyboardFocus solo NO
    /// alcanza: un click sobre algo no enfocable (el video, el fondo del board) no mueve el foco
    /// de teclado, y la caja quedaba abierta tragándose el próximo atajo.
    /// </summary>
    private void BeginNoteEdit()
    {
        if (_editingNote || _node is not ({ HasMedia: true } or { IsMissing: true })) return;

        _editingNote = true;
        NoteBox.Text = _node.Note ?? string.Empty;
        SyncNote();

        _noteWindow = Window.GetWindow(this);
        if (_noteWindow is not null)
        {
            _noteWindow.PreviewMouseDown += OnNoteWindowPreviewMouseDown;
            _noteWindow.Deactivated += OnNoteWindowDeactivated;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!_editingNote) return;
            NoteBox.Focus();
            NoteBox.SelectAll();
        });
    }

    private void OnNoteBoxKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                CommitNoteEdit();
                e.Handled = true;
                break;
            case Key.Escape:
                // Descartar: se cierra la caja SIN tocar la nota. ⚠ Handled: si no, el Esc
                // seguiría hasta la ventana y además saldría de la expansión o de pantalla completa.
                EndNoteEdit();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Un click fuera de la caja confirma. Preview y sin Handled: el click sigue su camino (si era
    /// sobre otro botón, además lo aprieta). Sobre el propio 📝 no: ese click ya confirma en su
    /// Click, y si confirmáramos acá el Click la volvería a abrir.
    /// </summary>
    private void OnNoteWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            (NoteBox.IsAncestorOf(source) || ReferenceEquals(source, NoteBox) ||
             NoteButton.IsAncestorOf(source) || ReferenceEquals(source, NoteButton))) return;
        CommitNoteEdit();
    }

    private void OnNoteWindowDeactivated(object? sender, EventArgs e) => CommitNoteEdit();

    /// <summary>Confirma lo tipeado (normalizado por el nodo: vacío = sin nota) y cierra la caja.</summary>
    private void CommitNoteEdit()
    {
        if (!_editingNote) return;
        var text = NoteBox.Text;
        EndNoteEdit();
        _node?.SetNote(text);
        DiagLog.Write($"note {_node?.Title} = \"{_node?.Note}\"");
    }

    /// <summary>
    /// Cierra la caja sin tocar la nota. Devuelve el foco a la ventana SOLO si seguía en la caja:
    /// sin eso, el Espacio o la A siguientes no llegan a los atajos (se saltean con una caja de
    /// texto enfocada); pero si el click que confirmó fue sobre OTRA caja (renombrar una pestaña,
    /// la nota de otro sector), robarle el foco la rompería.
    /// </summary>
    private void EndNoteEdit()
    {
        _editingNote = false;
        if (_noteWindow is not null)
        {
            _noteWindow.PreviewMouseDown -= OnNoteWindowPreviewMouseDown;
            _noteWindow.Deactivated -= OnNoteWindowDeactivated;
        }
        var window = _noteWindow;
        _noteWindow = null;
        var hadFocus = NoteBox.IsKeyboardFocusWithin;
        SyncNote();
        if (hadFocus && window is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (Keyboard.FocusedElement is not TextBox || ReferenceEquals(Keyboard.FocusedElement, NoteBox)) window.Focus();
            });
    }

    #endregion

    #region Efecto de foto (✨)

    private readonly ScaleTransform _stillScale = new();

    /// <summary>
    /// Lo pone MainWindow: el intervalo del slideshow MIENTRAS CORRE, null si no. Con él el Ken
    /// Burns dura exactamente lo que la pestaña está a la vista. Estático porque el slideshow es
    /// uno por ventana (y multi-instancia = procesos distintos), y la capa de render no tiene por
    /// qué conocer a MainWindow: solo lee un número.
    /// </summary>
    public static int? SlideshowIntervalSeconds { get; set; }

    /// <summary>Alterna la dirección del paneo en cada Ken Burns: dos fotos seguidas no se mueven igual.</summary>
    private static int _kenBurnsTurn;

    /// <summary>El ✨: solo con una imagen, "apretado" con un efecto puesto, y el tooltip dice cuál.</summary>
    private void SyncPhotoEffect()
    {
        var isImage = _node?.Kind == MediaKind.Image;
        var effect = _node?.PhotoEffect ?? PhotoEffect.None;
        PhotoEffectButton.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
        PhotoEffectButton.ToolTip =
            $"Efecto de la foto: {PhotoEffects.Label(effect)} · click: {PhotoEffects.Label(PhotoEffects.Next(effect))}";
        System.Windows.Automation.AutomationProperties.SetName(PhotoEffectButton, $"Efecto de la foto: {PhotoEffects.Label(effect)}");
        PhotoEffectButton.Background = effect != PhotoEffect.None ? PinnedFill : Brushes.Transparent;
        PhotoEffectButton.SetResourceReference(ForegroundProperty, effect != PhotoEffect.None ? "AccentBrush" : "DimTextBrush");
        SyncBackdrop();
    }

    /// <summary>Foto de la que salió la copia chica del fondo: para no re-escalarla en cada Sync.</summary>
    private BitmapSource? _backdropFor;
    private BitmapSource? _backdropSmall;

    /// <summary>
    /// El fondo desenfocado (ver el XAML): visible solo con imagen + efecto. La copia chica se
    /// hace UNA vez por foto y se congela: estirada a todo el sector con un blur moderado cuesta
    /// poco, y como el padre tiene BitmapCache el desenfoque no se recalcula mientras la foto de
    /// adelante se anima. Bajar una foto de 24 MP lleva algunos ms: por eso el caché por foto, y
    /// no por efecto (recorrer el ✨ no la vuelve a escalar).
    /// </summary>
    private void SyncBackdrop()
    {
        var source = _node?.ImageSource;
        var show = source is not null && PhotoEffects.ShowsBackdrop(_node!.Kind, _node.PhotoEffect);

        if (!ReferenceEquals(source, _backdropFor))
        {
            _backdropFor = source;
            _backdropSmall = null;
        }

        if (show && _backdropSmall is null && source is not null)
        {
            try
            {
                var scale = PhotoEffects.BackdropScale(source.PixelWidth, source.PixelHeight);
                BitmapSource small = scale >= 1.0
                    ? source
                    // CachedBitmap OnLoad materializa los píxeles chicos YA: un TransformedBitmap
                    // suelto puede re-leer la foto grande cada vez que WPF lo realiza.
                    : new CachedBitmap(new TransformedBitmap(source, new ScaleTransform(scale, scale)),
                        BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                if (small.CanFreeze && !small.IsFrozen) small.Freeze();
                _backdropSmall = small;
            }
            catch (Exception ex)
            {
                // Un formato raro que WIC no reescala: sin fondo (letterbox negro), nunca tumbar la vista.
                DiagLog.Write($"backdrop error: {ex.Message}");
                _backdropSmall = null;
            }
        }

        show &= _backdropSmall is not null;
        // Source no está bindeado en el Backdrop (solo en Still): asignarlo en código es seguro.
        Backdrop.Source = show ? _backdropSmall : null;
        BackdropHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Re-dispara el efecto en cada foto VISIBLE bajo <paramref name="root"/> (pestaña activa y
    /// panel fijado). Lo llama MainWindow al entrar/salir de pantalla completa: ahí la foto no
    /// cambia de visibilidad, así que IsVisibleChanged no dispara, y el usuario espera ver el
    /// efecto en el tamaño nuevo. Recorre el árbol visual en vez de suscribir cada vista a un
    /// evento estático: un evento estático retendría las vistas viejas de cada Rebuild.
    /// </summary>
    public static void ReplayPhotoEffects(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is SectorView view)
            {
                if (view.Still.IsVisible) view.PlayPhotoEffect();
                continue; // un sector no tiene sectores adentro
            }
            // Una pestaña de fondo está Collapsed: no hay nada visible que re-disparar abajo.
            if (child is UIElement { Visibility: not Visibility.Visible }) continue;
            ReplayPhotoEffects(child);
        }
    }

    /// <summary>
    /// Reproduce el efecto desde el principio. WPF puro sobre la Image (nunca el VideoView: un
    /// HWND no se escala ni se funde, airspace). Las animaciones van con BeginAnimation, una capa
    /// POR ENCIMA del valor base: no asignan valores locales a ninguna DP bindeada (la trampa
    /// OneWay del CLAUDE.md), y soltarlas (BeginAnimation null) devuelve el valor base.
    /// </summary>
    private void PlayPhotoEffect()
    {
        ResetPhotoEffect();
        if (_node is not { Kind: MediaKind.Image } node) return;

        switch (node.PhotoEffect)
        {
            case PhotoEffect.KenBurns:
            {
                // Lineal a propósito: con easing "frena" al final y se lee como que terminó;
                // lineal se lee como un movimiento de cámara continuo.
                // REPITE mientras se ve: acerca, aleja, acerca... (AutoReverse + Forever). Una sola
                // pasada con HoldEnd dejaba la foto quieta a los 10 s y parecía que el efecto no
                // andaba (sobre todo al pasar a pantalla completa). Con el slideshow corriendo, UN
                // tramo (la ida) sigue durando el intervalo: el zoom de ida termina cuando cambia la
                // pestaña, como antes.
                var duration = new Duration(PhotoEffects.KenBurnsDuration(SlideshowIntervalSeconds));
                Animate(_stillScale, ScaleTransform.ScaleXProperty, 1.0, PhotoEffects.KenBurnsEndScale, duration, null, repeat: true);
                Animate(_stillScale, ScaleTransform.ScaleYProperty, 1.0, PhotoEffects.KenBurnsEndScale, duration, null, repeat: true);

                // Paneo leve moviendo el ORIGEN del zoom (RenderTransformOrigin, relativo 0..1) y
                // no con un TranslateTransform en píxeles: no depende de ActualWidth, que en una
                // pestaña recién activada todavía vale 0 (el layout no corrió). Con el origen en
                // [0,1] y la escala ≥ 1 el borde del ELEMENTO no entra al cuadro, pero el de la
                // FOTO sí puede: con Stretch=Uniform y otra proporción que el sector, la foto deja
                // franjas y su borde se agranda y se corre con ella. Eso lo tapa el fondo
                // desenfocado (SyncBackdrop), no esta cuenta. Desplazamiento visible al final:
                // 0,12 × 0,2 ≈ 2,4% del ancho. La diagonal alterna; la vuelta desanda el mismo camino.
                var turn = _kenBurnsTurn++;
                var to = new Point(0.5 + (turn % 2 == 0 ? 0.2 : -0.2), 0.5 + (turn / 2 % 2 == 0 ? 0.15 : -0.15));
                Still.BeginAnimation(RenderTransformOriginProperty,
                    new PointAnimation(new Point(0.5, 0.5), to, duration)
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                    });
                break;
            }
            case PhotoEffect.PunchIn:
            {
                var duration = new Duration(TimeSpan.FromMilliseconds(PhotoEffects.PunchInMs));
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                Animate(_stillScale, ScaleTransform.ScaleXProperty, PhotoEffects.PunchInStartScale, 1.0, duration, ease);
                Animate(_stillScale, ScaleTransform.ScaleYProperty, PhotoEffects.PunchInStartScale, 1.0, duration, ease);
                Animate(Still, OpacityProperty, 0, 1, duration, ease);
                break;
            }
            case PhotoEffect.Fade:
                Animate(Still, OpacityProperty, 0, 1, new Duration(TimeSpan.FromMilliseconds(PhotoEffects.FadeMs)), null);
                break;
        }
    }

    /// <summary>Suelta toda animación: la foto vuelve a 100%, centrada y opaca (los valores base).</summary>
    private void ResetPhotoEffect()
    {
        _stillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _stillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Still.BeginAnimation(RenderTransformOriginProperty, null);
        Still.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>
    /// HoldEnd: un efecto de una pasada (punch-in, fundido) se queda en su último cuadro, no salta
    /// atrás. <paramref name="repeat"/>: ida y vuelta para siempre (Ken Burns); se suelta en
    /// ResetPhotoEffect, al esconderse la foto, así que no corre en pestañas de fondo.
    /// </summary>
    private static void Animate(IAnimatable target, DependencyProperty property,
        double from, double to, Duration duration, IEasingFunction? ease, bool repeat = false) =>
        target.BeginAnimation(property, new DoubleAnimation(from, to, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
            AutoReverse = repeat,
            RepeatBehavior = repeat ? RepeatBehavior.Forever : new RepeatBehavior(1),
        });

    #endregion

    /// <summary>
    /// Los chips "N×" de zoom: visibles solo con zoom &gt; 1, y un click vuelve a 1×. WPF puro, en
    /// el transporte (track); nunca encima del video (airspace).
    /// </summary>
    private void SyncZoomChips()
    {
        var track = _node?.TrackZoom ?? 1;
        TrackZoomChip.Visibility = track > 1.001 ? Visibility.Visible : Visibility.Collapsed;
        TrackZoomChip.Content = ZoomLabel(track);
        TrackZoomChip.ToolTip = $"Zoom del track: {ZoomLabel(track)} (rueda sobre el track; Shift+rueda corre) · click o 0: volver a 1×";

        var image = _node?.ImageZoom ?? 1;
        var zoomable = _node?.Kind is MediaKind.Image or MediaKind.Video;
        ImageZoomChip.Visibility = zoomable && image > 1.001 ? Visibility.Visible : Visibility.Collapsed;
        ImageZoomChip.Content = ZoomLabel(image);
        ImageZoomChip.ToolTip = $"Zoom de la imagen: {ZoomLabel(image)} (rueda sobre la imagen; arrastrá para mover) · click o 0: volver a 1×";
        // El cursor de "mover" solo cuando arrastrar hace algo. Sobre el video lo pinta (o no) la
        // ventana nativa de VLC: es una pista, no una garantía.
        MediaArea.Cursor = zoomable && image > 1.001 ? Cursors.SizeAll : null;
    }

    /// <summary>"4×", "1,6×": una decimal alcanza para saber cuánto acercaste.</summary>
    private static string ZoomLabel(double zoom) => $"{zoom:0.#}×";

    private void SyncTimeLabel()
    {
        if (_node is null || _node.DurationMs <= 0)
        {
            TimeLabel.Text = string.Empty;
            return;
        }

        TimeLabel.Text = $"{Fmt(_node.PositionMs)} / {Fmt(_node.DurationMs)}";
    }

    private static string Fmt(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        // Décimas y no milésimas: con milésimas el número cambia tan rápido que no se lee, y al
        // posicionar markers lo que necesitás ver es el orden de magnitud, no el dígito exacto.
        return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }

    /// <summary>
    /// Suelta la superficie de video sin tocar el modelo. Lo llama <c>BoardView</c> antes de
    /// tirar el árbol visual al reconstruir el layout: el <c>MediaPlayer</c> vive en el
    /// <see cref="SectorNode"/> y SOBREVIVE a la reconstrucción (por eso el clip sigue
    /// reproduciendo después de partir un sector), pero el VideoView que lo mostraba no —
    /// hostea una ventana nativa que hay que desenganchar a mano o queda colgada.
    /// </summary>
    public void Detach()
    {
        if (_editingNote) EndNoteEdit();
        HookVideoCrop(null);
        Video.MediaPlayer = null;
        if (Video is IDisposable disposable) disposable.Dispose();
        if (_node is not null) _node.PropertyChanged -= OnNodeChanged;
        if (_board is not null) _board.PropertyChanged -= OnBoardChanged;
    }

    #region Zoom de la imagen (rueda sobre la foto o el video)

    /// <summary>
    /// Zoom de una FOTO: matriz propia sobre <c>StillZoomHost</c> (padre de la Image), compuesta
    /// con los transforms del efecto que viven en la Image. Nuestra, no bindeada: asignarle la
    /// matriz es seguro.
    /// </summary>
    private readonly MatrixTransform _photoZoom = new();

    /// <summary>El player al que se le aplica el crop y lo último que se le puso (para no repetir llamadas a libvlc).</summary>
    private MediaPlayer? _cropPlayer;
    private string? _appliedCrop;

    /// <summary>Tamaño en píxeles del archivo que suena (0 = todavía sin vout). Uno por player.</summary>
    private (int W, int H) _videoSize;

    private bool _imageZoomQueued;

    /// <summary>
    /// Zoom y centro cambian juntos (tres propiedades por muesca): se aplican UNA vez, en la vuelta
    /// siguiente del Dispatcher, para no mandarle a VLC tres crops por muesca (dos con un estado a
    /// medio escribir).
    /// </summary>
    private void QueueImageZoom()
    {
        if (_imageZoomQueued) return;
        _imageZoomQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _imageZoomQueued = false;
            ApplyPhotoZoom();
            ApplyVideoCrop();
            SyncZoomChips();
        });
    }

    /// <summary>
    /// Tamaño del contenido que se ve, para medir contra él el ancla y el arrastre: la foto (en
    /// DIP, su aspecto) o el video (píxeles del archivo, ya con vout). null = no hay zoom de
    /// imagen (audio, vacío, ausente, video sin vout todavía).
    /// ⚠ El aspecto del video sale de los píxeles: un archivo con píxeles no cuadrados (SAR ≠ 1,
    /// raro) desalinea un poco el ancla, nunca el recorte (que es en píxeles del archivo).
    /// </summary>
    private (double W, double H)? ZoomContentSize() => _node?.Kind switch
    {
        MediaKind.Image when _node.ImageSource is { Width: > 0, Height: > 0 } src => (src.Width, src.Height),
        MediaKind.Video when VideoSize() is { W: > 0 } size => (size.W, size.H),
        _ => null,
    };

    private (int W, int H) VideoSize()
    {
        if (_videoSize.W > 0 || _cropPlayer is not { } player) return _videoSize;
        uint w = 0, h = 0;
        if (player.Size(0, ref w, ref h) && w > 0 && h > 0) _videoSize = ((int)w, (int)h);
        return _videoSize;
    }

    private (double X, double Y, double W, double H) ZoomRect((double W, double H) content) =>
        ImageZoom.FitRect(MediaArea.ActualWidth, MediaArea.ActualHeight, content.W, content.H);

    /// <summary>
    /// Rueda sobre la imagen: acerca/aleja (1×..8×) dejando bajo el cursor el mismo punto.
    ///
    /// ⚠ Sobre el VIDEO la rueda llega igual a WPF, MEDIDO (no supuesto): el HWND hosteado no se
    /// queda con WM_MOUSEWHEEL (VLC corre con EnableMouseInput = false) y Windows la sube a la
    /// ventana de WPF, que la rutea al elemento bajo el cursor (el VideoView, adentro de MediaArea).
    /// Lo mismo que el doble click. Ver CLAUDE.md "Zoom con la rueda".
    /// </summary>
    private void OnMediaWheel(object sender, MouseWheelEventArgs e)
    {
        if (_node is not { } node || ZoomContentSize() is not { } content) return;
        e.Handled = true;

        var at = e.GetPosition(MediaArea);
        var (ax, ay) = ImageZoom.ToRect(ZoomRect(content), at.X, at.Y);
        DiagLog.Write($"zoom image wheel {node.Title} en={at.X:0},{at.Y:0} ancla={ax:0.###},{ay:0.###}");
        var zoom = ImageZoom.Step(node.ImageZoom, e.Delta);
        var (cx, cy) = ImageZoom.ZoomAround(node.ImageZoom, node.ImageCenterX, node.ImageCenterY, zoom, ax, ay);
        node.ImageZoom = zoom;
        node.ImageCenterX = cx;
        node.ImageCenterY = cy;
    }

    private Point? _panFrom;
    private bool _panning;

    /// <summary>
    /// Arrastre = paneo, SOLO con zoom. Se ARMA al apretar y recién captura el mouse al superar el
    /// umbral de arrastre del sistema: un click o un doble click (copiar el path) sobre la imagen
    /// siguen siendo eso. El arrastre para intercambiar sigue siendo de la cabecera (otro elemento).
    /// </summary>
    private void OnMediaPanDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1 || _node is not { ImageZoom: > 1.001 } || ZoomContentSize() is null) return;
        _panFrom = e.GetPosition(MediaArea);
        _panning = false;
    }

    private void OnMediaPanMove(object sender, MouseEventArgs e)
    {
        if (_panFrom is not { } from || _node is not { } node) return;
        if (e.LeftButton != MouseButtonState.Pressed || ZoomContentSize() is not { } content)
        {
            EndPan();
            return;
        }

        var p = e.GetPosition(MediaArea);
        if (!_panning)
        {
            if (Math.Abs(p.X - from.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            // Con captura: el arrastre sigue aunque el cursor salga del sector (o pase sobre el HWND).
            _panning = MediaArea.CaptureMouse();
        }

        var rect = ZoomRect(content);
        if (rect.W <= 0 || rect.H <= 0) return;
        var (cx, cy) = ImageZoom.Pan(node.ImageZoom, node.ImageCenterX, node.ImageCenterY,
            (p.X - from.X) / rect.W, (p.Y - from.Y) / rect.H);
        node.ImageCenterX = cx;
        node.ImageCenterY = cy;
        _panFrom = p;
        e.Handled = true;
    }

    private void OnMediaPanUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning) e.Handled = true;
        EndPan();
    }

    private void EndPan()
    {
        _panFrom = null;
        if (!_panning) return;
        _panning = false;
        if (MediaArea.IsMouseCaptured) MediaArea.ReleaseMouseCapture();
    }

    /// <summary>Foto: la matriz del padre según zoom/centro y el rectángulo donde se dibuja (cambia con el tamaño del sector).</summary>
    private void ApplyPhotoZoom()
    {
        var node = _node;
        if (node is not { Kind: MediaKind.Image, ImageSource: { } src } || node.ImageZoom <= 1.001 ||
            src.Width <= 0 || src.Height <= 0)
        {
            if (!_photoZoom.Matrix.IsIdentity) _photoZoom.Matrix = Matrix.Identity;
            return;
        }

        var rect = ImageZoom.FitRect(StillZoomHost.ActualWidth, StillZoomHost.ActualHeight, src.Width, src.Height);
        var (scale, dx, dy) = ImageZoom.PhotoTransform(rect, node.ImageZoom, node.ImageCenterX, node.ImageCenterY);
        _photoZoom.Matrix = new Matrix(scale, 0, 0, scale, dx, dy);
        DiagLog.Write($"zoom image {node.Title} {node.ImageZoom:0.##}x foto centro={node.ImageCenterX:0.###},{node.ImageCenterY:0.###}");
    }

    /// <summary>
    /// Engancha el player cuyo crop manejamos. El crop vive en el PLAYER: un player nuevo (Remount
    /// al partir/cerrar, cambio original ↔ ping-pong) arranca sin recorte. Se re-aplica cuando VLC
    /// avisa que tiene vout (recién ahí se conoce el tamaño del archivo), y también en cada vout
    /// NUEVO del mismo player (RestartFrom reabre el archivo).
    /// </summary>
    private void HookVideoCrop(MediaPlayer? player)
    {
        if (ReferenceEquals(player, _cropPlayer)) return;
        if (_cropPlayer is not null && _voutHandler is not null) _cropPlayer.Vout -= _voutHandler;
        _cropPlayer = player;
        _voutHandler = null;
        _appliedCrop = null;
        _videoSize = default;
        if (player is null) return;
        _voutHandler = (_, e) => OnVout(player, e.Count);
        player.Vout += _voutHandler;
        ApplyVideoCrop();
    }

    private EventHandler<MediaPlayerVoutEventArgs>? _voutHandler;

    /// <summary>
    /// ⚠ Llega en un hilo de VLC: ahí NO se llama a libvlc (puede trabarse contra su propio lock).
    /// Se pasa al Dispatcher y se re-aplica desde cero (vout nuevo = sin el crop de antes en caché).
    /// ⚠ El player sale de la CLAUSURA y no del <c>sender</c>: LibVLCSharp manda como sender su
    /// administrador de eventos interno (MediaPlayerEventManager), no el MediaPlayer — medido; con
    /// <c>sender as MediaPlayer</c> el crop no se re-aplicaba nunca tras un re-montaje.
    /// </summary>
    private void OnVout(MediaPlayer player, int count)
    {
        if (count == 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(player, _cropPlayer)) return;
            _appliedCrop = null;
            _videoSize = default;
            ApplyVideoCrop();
        });
    }

    /// <summary>
    /// Video: el zoom es un RECORTE de libvlc (<c>CropGeometry</c>, "WxH+X+Y" en píxeles del archivo
    /// que suena), en vivo, sin reabrir nada. Un transform de WPF no sirve: el video es un HWND
    /// nativo (airspace), WPF no lo escala. Mismo aspecto que el original, así VLC lo estira al
    /// mismo rectángulo que venías mirando. null = sin recorte (1×).
    /// </summary>
    private void ApplyVideoCrop()
    {
        if (_cropPlayer is not { } player || _node is not { } node) return;
        var size = VideoSize();
        var crop = size.W > 0 ? ImageZoom.Crop(node.ImageZoom, node.ImageCenterX, node.ImageCenterY, size.W, size.H) : null;
        var geometry = crop is { } c ? ImageZoom.CropGeometry(c) : null;
        if (geometry == _appliedCrop) return;

        player.CropGeometry = geometry;
        _appliedCrop = geometry;
        DiagLog.Write($"zoom image {node.Title} {node.ImageZoom:0.##}x crop={geometry ?? "none"} src={size.W}x{size.H}");
    }

    #endregion

    #region Drag & drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // Dos arrastres distintos caen acá: archivos desde Explorer, y media de OTRO sector.
        if (e.Data.GetDataPresent(SectorMediaFormat))
        {
            var moving = _dragSource is not null && !ReferenceEquals(_dragSource, _node);
            DragLogState($"DragOver sobre '{_node?.Title}' (video visible: {Video.Visibility == Visibility.Visible}) -> aceptado: {moving}");
            e.Effects = moving ? DragDropEffects.Move : DragDropEffects.None;
            DropVeil.Visibility = moving ? Visibility.Visible : Visibility.Collapsed;
            DropVeilText.Text = _node is { HasMedia: true } or { IsMissing: true }
                ? "Intercambiar"
                : "Mover acá";
            e.Handled = true;
            return;
        }

        var accepted = FirstSupported(e) is not null;

        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        DropVeil.Visibility = accepted ? Visibility.Visible : Visibility.Collapsed;
        DropVeilText.Text = "Soltá acá";

        // Handled=true corta la burbuja hacia arriba: sin esto, el sector padre y la ventana
        // también procesarían el mismo arrastre y el archivo podría caer en el sector equivocado.
        e.Handled = true;
    }

    /// <summary>
    /// ⚠ DragLeave BURBUJEA DESDE LOS HIJOS. Cada vez que el cursor pasa de un elemento interno
    /// a otro (del hint al fondo, del fondo al header) se dispara un DragLeave que sube hasta
    /// acá — aunque el cursor NUNCA salió del sector. Apagar el velo a ciegas en ese evento es
    /// lo que producía el parpadeo.
    ///
    /// Por eso se verifica la geometría: el velo se apaga solo si el cursor está de verdad
    /// FUERA de los límites del sector.
    /// </summary>
    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var p = e.GetPosition(this);
        var outside = p.X < 0 || p.Y < 0 || p.X > ActualWidth || p.Y > ActualHeight;
        if (outside) DropVeil.Visibility = Visibility.Collapsed;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropVeil.Visibility = Visibility.Collapsed;

        // Movimiento de media entre sectores: intercambia contenidos. Ver BoardViewModel.SwapMedia.
        if (e.Data.GetDataPresent(SectorMediaFormat))
        {
            DragLog($"DROP sobre '{_node?.Title}' desde '{_dragSource?.Title}'");

            if (_dragSource is { } origin && _node is not null && !ReferenceEquals(origin, _node))
            {
                Board?.SwapMedia(origin, _node);
                DragLog("  -> intercambio EJECUTADO");
            }
            else
            {
                DragLog("  -> ignorado (mismo sector o sin origen)");
            }

            e.Handled = true;
            return;
        }

        var path = FirstSupported(e);
        if (path is null || _node is null) return;

        // Adopt() decide re-vincular o reemplazar según el estado del sector. Ver SectorNode.
        _node.Adopt(path);
        Board?.Select(_node);
        e.Handled = true;
    }

    /// <summary>
    /// Primer archivo SOPORTADO del arrastre. Se toma solo uno a propósito: un sector muestra un
    /// clip. Soltar una carpeta entera con 40 videos y que la app decida cuál va sería adivinar.
    /// </summary>
    private static string? FirstSupported(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return null;

        return files.FirstOrDefault(MediaKinds.IsSupported);
    }

    #endregion
}
