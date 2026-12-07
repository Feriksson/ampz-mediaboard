using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AmpzMediaBoard.Controls;

/// <summary>
/// La timeline del clip con la ZONA DE LOOP: riel completo, región marcada, playhead y dos
/// markers arrastrables (A = inicio, B = fin).
///
/// Está escrito con posicionamiento manual sobre un Canvas y NO con un Slider tuneado ni con
/// bindings de layout. La razón: acá hay cuatro elementos cuya posición depende de la MISMA
/// conversión ms→píxel, que además cambia con cada resize del sector. Centralizar esa conversión
/// en un solo método (<see cref="Relayout"/>) es lo que evita que los markers y el playhead
/// terminen desfasados entre sí — el bug clásico de este control.
/// </summary>
public partial class LoopTimeline : UserControl
{
    /// <summary>
    /// Separación mínima entre markers, en ms. Sin un mínimo, el usuario puede colapsar la zona
    /// a cero de un arrastre y el loop deja de tener sentido (además de meter a EnforceLoop en
    /// una ráfaga de seeks). 120ms ≈ 3 frames a 25fps: chico pero siempre reproducible.
    /// </summary>
    private const double MinSpanMs = 120;

    /// <summary>
    /// Milisegundos por píxel en el modo de AJUSTE FINO (arrastrar con Shift).
    ///
    /// ⚠ Esto existe por una limitación REAL del control, no por capricho: el riel mapea el clip
    /// ENTERO sobre el ancho del sector, así que el paso mínimo de un arrastre normal es
    /// `duración / ancho`. En un clip de 10 minutos dentro de un sector de 400px eso da 1,5
    /// SEGUNDOS por píxel — el usuario lo reporta como "los markers no tienen sensibilidad".
    /// Con Shift el delta deja de ser proporcional a la duración y pasa a ser absoluto: 10ms por
    /// píxel, así podés apoyar el marker en el frame que querés por más largo que sea el clip.
    /// </summary>
    private const double FineMsPerPixel = 10;

    /// <summary>Se dispara cuando el usuario pide moverse a una posición (click en el riel).</summary>
    public event EventHandler<double>? SeekRequested;

    public LoopTimeline()
    {
        InitializeComponent();

        SizeChanged += (_, _) => Relayout();
        ThumbA.DragDelta += (_, e) => DragMarker(isStart: true, e.HorizontalChange);
        ThumbB.DragDelta += (_, e) => DragMarker(isStart: false, e.HorizontalChange);
        Root.MouseLeftButtonDown += OnTrackClick;
        // Rueda = zoom del track alrededor del cursor; Shift+rueda = correr la ventana. Ver OnWheel.
        Root.MouseWheel += OnWheel;
    }

    #region Dependency properties

    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(0d, OnVisualPropertyChanged));

    /// <summary>
    /// ⚠ Esta propiedad es de SOLO LECTURA para el control: la timeline NO es dueña del tiempo,
    /// el reproductor lo es. Por eso —a diferencia de LoopStart/LoopEnd— NO lleva
    /// <c>BindsTwoWayByDefault</c>: un binding sin Mode explícito queda OneWay, que es lo correcto.
    ///
    /// NUNCA le asignes un valor desde adentro del control. En WPF, asignarle un valor LOCAL a
    /// una DependencyProperty con binding OneWay **destruye la BindingExpression** (el valor
    /// local tiene más precedencia y reemplaza la expresión). El binding no se recupera nunca
    /// más: la marca del playhead queda clavada para siempre. Bug real, ya pasó una vez.
    /// Para moverse, se dispara <see cref="SeekRequested"/> y el valor vuelve por el binding.
    /// </summary>
    public static readonly DependencyProperty PositionMsProperty = DependencyProperty.Register(
        nameof(PositionMs), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(0d, OnVisualPropertyChanged));

    public static readonly DependencyProperty LoopStartMsProperty = DependencyProperty.Register(
        nameof(LoopStartMs), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnVisualPropertyChanged));

    public static readonly DependencyProperty LoopEndMsProperty = DependencyProperty.Register(
        nameof(LoopEndMs), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnVisualPropertyChanged));

    /// <summary>
    /// Picos 0..1 de la onda del audio, repartidos parejo sobre el clip ENTERO (DurationMs). null o
    /// vacío = timeline lisa, como siempre.
    /// ⚠ Como PositionMs: OneWay, SIN BindsTwoWayByDefault, y NUNCA se le asigna un valor desde
    /// adentro del control (mataría el binding para siempre, ver PositionMsProperty). Solo se lee.
    /// </summary>
    public static readonly DependencyProperty PeaksProperty = DependencyProperty.Register(
        nameof(Peaks), typeof(float[]), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(null, OnVisualPropertyChanged));

    public float[]? Peaks
    {
        get => (float[]?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double DurationMs
    {
        get => (double)GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    public double PositionMs
    {
        get => (double)GetValue(PositionMsProperty);
        set => SetValue(PositionMsProperty, value);
    }

    public double LoopStartMs
    {
        get => (double)GetValue(LoopStartMsProperty);
        set => SetValue(LoopStartMsProperty, value);
    }

    public double LoopEndMs
    {
        get => (double)GetValue(LoopEndMsProperty);
        set => SetValue(LoopEndMsProperty, value);
    }

    /// <summary>
    /// Zoom del track (1× = el clip entero en el riel). TwoWay por defecto, como LoopStart/LoopEnd:
    /// el control lo ESCRIBE (rueda) y el dueño es el SectorNode (runtime, no se persiste). Un
    /// SetValue sobre una DP TwoWay empuja al origen y el binding sigue vivo — la trampa del valor
    /// local es solo de las OneWay (PositionMs, Peaks).
    /// </summary>
    public static readonly DependencyProperty ViewZoomProperty = DependencyProperty.Register(
        nameof(ViewZoom), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnVisualPropertyChanged));

    /// <summary>Inicio de la ventana visible, en ms. TwoWay, mismo dueño que ViewZoom. Se sanea al dibujar (TimelineZoom.Window).</summary>
    public static readonly DependencyProperty ViewStartMsProperty = DependencyProperty.Register(
        nameof(ViewStartMs), typeof(double), typeof(LoopTimeline),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnVisualPropertyChanged));

    public double ViewZoom
    {
        get => (double)GetValue(ViewZoomProperty);
        set => SetValue(ViewZoomProperty, value);
    }

    public double ViewStartMs
    {
        get => (double)GetValue(ViewStartMsProperty);
        set => SetValue(ViewStartMsProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var timeline = (LoopTimeline)d;
        // Seguir al playhead: solo cuando se MUEVE (tick de reproducción). Escribe ViewStartMs (TwoWay,
        // seguro), que vuelve a entrar acá y hace el Relayout con la ventana nueva.
        if (e.Property == PositionMsProperty &&
            TimelineZoom.Follow(timeline.DurationMs, timeline.ViewZoom, timeline.ViewStartMs,
                (double)e.OldValue, (double)e.NewValue) is { } start)
        {
            timeline.ViewStartMs = start;
        }
        timeline.Relayout();
    }

    #endregion

    /// <summary>Ancho útil en píxeles. Nunca cero: se usa como divisor.</summary>
    private double Usable => Math.Max(1, ActualWidth);

    /// <summary>La ventana visible saneada (con zoom 1, el clip entero). TODA conversión pasa por acá.</summary>
    private (double StartMs, double EndMs) View => TimelineZoom.Window(DurationMs, ViewZoom, ViewStartMs);

    /// <summary>
    /// ms → x dentro de la ventana. Lo que cae fuera se acota a un poco más allá de los bordes:
    /// queda oculto por el ClipToBounds del control (un marker fuera de la ventana NO se apila en
    /// el borde, que se leería como "la zona termina acá") sin mandarle a WPF coordenadas enormes.
    /// </summary>
    private double MsToX(double ms)
    {
        if (DurationMs <= 0) return 0;
        var (start, end) = View;
        return Math.Clamp(TimelineZoom.MsToX(ms, start, end, Usable), -50, Usable + 50);
    }

    private double XToMs(double x)
    {
        if (DurationMs <= 0) return 0;
        var (start, end) = View;
        return TimelineZoom.XToMs(x, start, end, Usable);
    }

    /// <summary>
    /// Reposiciona TODO desde la misma conversión. Se llama en cada cambio de propiedad y en
    /// cada resize; es barato (cuatro asignaciones de Canvas.Left y dos anchos).
    /// </summary>
    private void Relayout()
    {
        if (!IsLoaded && ActualWidth <= 0) return;

        Track.Width = Usable;

        var xa = MsToX(LoopStartMs);
        var xb = MsToX(LoopEndMs);

        Canvas.SetLeft(LoopRegion, xa);
        LoopRegion.Width = Math.Max(0, xb - xa);

        // Los markers se posicionan por su CENTRO: si los pusiéramos por el borde izquierdo, el
        // marker B quedaría medio ancho más allá del fin real de la zona.
        Canvas.SetLeft(ThumbA, xa - ThumbA.Width / 2);
        Canvas.SetLeft(ThumbB, xb - ThumbB.Width / 2);

        Canvas.SetLeft(Playhead, MsToX(PositionMs) - 1);

        RebuildWave();

        // Sin clip cargado no hay nada que marcar: escondemos los markers en vez de dejarlos
        // amontonados en el cero, que se lee como un control roto.
        var visible = DurationMs > 0 ? Visibility.Visible : Visibility.Collapsed;
        ThumbA.Visibility = visible;
        ThumbB.Visibility = visible;
        LoopRegion.Visibility = visible;
        Playhead.Visibility = visible;
    }

    /// <summary>Centro vertical de la onda: el del riel (Canvas.Top 14 + alto 10 / 2).</summary>
    private const double WaveCenterY = 19;

    /// <summary>Media altura máxima: de 10 a 28, más alta que el riel pero dentro del control (30).</summary>
    private const double WaveHalfHeight = 9;

    private float[]? _wavePeaks;
    private int _waveWidth = -1;
    private double _waveStartMs = -1;
    private double _waveEndMs = -1;

    /// <summary>
    /// Rearma la onda SOLO si cambiaron los picos, el ancho o la VENTANA (zoom/corrimiento):
    /// Relayout corre en cada tick del playhead (~30 por segundo) y rehacer la geometría ahí sería
    /// tirar CPU por nada. La ventana cambia con la rueda o con un salto de página del seguimiento:
    /// eventos sueltos, no 30 por segundo.
    ///
    /// Se reduce a UNA columna por píxel (máximo de los picos que caen en ella): con 1500 picos en
    /// 300 px se dibujan 600 puntos y no 3000. Es un polígono simétrico (borde de arriba de izquierda
    /// a derecha y el de abajo de vuelta), en una StreamGeometry CONGELADA: WPF la rasteriza y no la
    /// vuelve a tocar mientras el playhead se mueve. Mapea lineal la VENTANA sobre el ancho, que es la
    /// misma escala que MsToX (el archivo es el original: DurationMs es su duración). Con mucho zoom
    /// varias columnas caen en el mismo pico (1500 picos por clip): se ve escalonada, y es honesto —
    /// no hay más resolución que esa.
    /// </summary>
    private void RebuildWave()
    {
        var peaks = Peaks;
        var width = (int)Math.Round(Usable);
        var show = peaks is { Length: > 0 } && DurationMs > 0;
        Wave.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            _wavePeaks = null;
            return;
        }
        var (startMs, endMs) = View;
        if (ReferenceEquals(peaks, _wavePeaks) && width == _waveWidth &&
            startMs == _waveStartMs && endMs == _waveEndMs) return;
        _wavePeaks = peaks;
        _waveWidth = width;
        _waveStartMs = startMs;
        _waveEndMs = endMs;

        // La ventana en índices de picos (fraccionarios): la columna x cubre [first + x·per, first + (x+1)·per).
        var first = startMs / DurationMs * peaks!.Length;
        var perColumn = (endMs - startMs) / DurationMs * peaks.Length / width;
        var columns = new float[width];
        for (var x = 0; x < width; x++)
        {
            var from = Math.Clamp((int)(first + x * perColumn), 0, peaks.Length - 1);
            var to = Math.Max(from + 1, (int)(first + (x + 1) * perColumn));
            var max = 0f;
            for (var i = from; i < to && i < peaks.Length; i++) max = Math.Max(max, peaks[i]);
            columns[x] = max;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            // Medio píxel mínimo: el silencio se ve como una línea fina, no como un hueco (que se
            // leería como "no hay onda").
            static double H(float p) => Math.Max(0.5, p * WaveHalfHeight);
            ctx.BeginFigure(new Point(0, WaveCenterY - H(columns[0])), isFilled: true, isClosed: true);
            for (var x = 1; x < width; x++) ctx.LineTo(new Point(x, WaveCenterY - H(columns[x])), false, false);
            for (var x = width - 1; x >= 0; x--) ctx.LineTo(new Point(x + 1, WaveCenterY + H(columns[x])), false, false);
        }
        geometry.Freeze();
        Wave.Data = geometry;
    }

    private void DragMarker(bool isStart, double deltaX)
    {
        if (DurationMs <= 0) return;

        // El delta viene en píxeles: se convierte a ms y se SUMA al valor actual. Convertir la
        // posición absoluta del mouse sería equivalente pero acumularía el offset del punto
        // donde agarraste el marker, y el marker "saltaría" al empezar a arrastrar.
        //
        // Sumar (y no recalcular desde el pixel) es además lo que hace posible el ajuste fino:
        // los ms fraccionarios se ACUMULAN en el double en vez de perderse contra la grilla de
        // píxeles del riel.
        // Con zoom el paso es el de la VENTANA: acercar el track es justamente la forma de ganar
        // precisión en un clip largo sin tener que acordarse del Shift.
        var (viewStart, viewEnd) = View;
        var msPerPixel = (viewEnd - viewStart) / Usable;

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            // El fino nunca puede ser MÁS GRUESO que el normal: en un clip corto dentro de un
            // sector ancho, el arrastre normal ya puede ser más preciso que 10ms/px. El /4
            // garantiza que Shift siempre se sienta como un ajuste fino y no como un cambio de
            // velocidad al azar.
            msPerPixel = Math.Min(FineMsPerPixel, msPerPixel / 4);
        }

        var deltaMs = deltaX * msPerPixel;

        if (isStart)
        {
            LoopStartMs = Math.Clamp(LoopStartMs + deltaMs, 0, Math.Max(0, LoopEndMs - MinSpanMs));
        }
        else
        {
            LoopEndMs = Math.Clamp(LoopEndMs + deltaMs, LoopStartMs + MinSpanMs, DurationMs);
        }
    }

    private void OnTrackClick(object sender, MouseButtonEventArgs e)
    {
        // Si el click cayó sobre un marker, es el arranque de un arrastre, no una búsqueda.
        if (e.OriginalSource is Thumb || DurationMs <= 0) return;

        // Se pide el seek y NADA MÁS. Acá había un `PositionMs = ms;` que parecía inofensivo
        // ("muevo la marca al instante") y era el bug: al ser una asignación LOCAL sobre una DP
        // con binding OneWay, mataba el binding y el playhead no se movía nunca más.
        // No hace falta ningún atajo visual: el dueño del sector hace el seek, el reproductor
        // actualiza su posición y el valor vuelve por el binding en la misma vuelta del Dispatcher.
        SeekRequested?.Invoke(this, XToMs(e.GetPosition(Root).X));
        e.Handled = true;
    }

    /// <summary>
    /// Rueda sobre el track: acerca/aleja la ventana dejando el instante bajo el cursor en el mismo
    /// píxel. Shift+rueda CORRE la ventana (rueda arriba = hacia el principio).
    ///
    /// ⚠ El corrimiento es Shift+rueda y NO arrastrar el riel: el click en el riel ya es "buscar"
    /// (seek inmediato al apretar) y el arrastre con Shift es el ajuste fino de los markers. Un
    /// tercer significado del mismo gesto sería adivinar la intención por la distancia del arrastre.
    /// Shift+rueda es la convención de "scroll horizontal" de Windows y no choca con nada.
    /// Handled: la rueda no sigue subiendo (nada arriba la usa hoy, pero un ScrollViewer futuro sí).
    /// </summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (DurationMs <= 0) return;
        e.Handled = true;

        var (start, end) = View;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            ViewStartMs = TimelineZoom.Pan(DurationMs, ViewZoom, ViewStartMs,
                -e.Delta / 120.0 * TimelineZoom.PanFraction * (end - start));
            DiagLog.Write($"zoom track pan {ViewZoom:0.##}x ventana={View.StartMs:0}-{View.EndMs:0}");
            return;
        }

        var anchor = XToMs(e.GetPosition(Root).X);
        var zoom = TimelineZoom.Step(ViewZoom, e.Delta, DurationMs);
        // El inicio se calcula contra el estado VIEJO y se asigna después del zoom: cada asignación
        // re-dibuja, y el cuadro intermedio (zoom nuevo, inicio viejo) lo sanea Window. Ni se ve.
        var newStart = TimelineZoom.ZoomAround(DurationMs, ViewZoom, ViewStartMs, zoom, anchor);
        ViewZoom = zoom;
        ViewStartMs = newStart;
        DiagLog.Write($"zoom track {zoom:0.##}x ancla={anchor:0} ventana={View.StartMs:0}-{View.EndMs:0}");
    }
}
