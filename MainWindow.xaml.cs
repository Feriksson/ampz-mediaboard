using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AmpzMediaBoard.Board;
using AmpzMediaBoard.Layout;
using AmpzMediaBoard.Media;
using AmpzMediaBoard.Persistence;

namespace AmpzMediaBoard;

public partial class MainWindow : Window
{
    /// <summary>
    /// Las pestañas del archivo abierto, en el orden de la tira. SIEMPRE hay al menos una: quitar
    /// la última deja una vacía, igual que cerrar el último sector lo vacía en vez de eliminarlo —
    /// la ventana nunca queda sin board.
    /// </summary>
    private readonly ObservableCollection<BoardTab> _tabs = [];

    /// <summary>La pestaña visible. Todos los atajos y botones de la barra actúan sobre ella.</summary>
    private BoardTab? _active;

    private BoardViewModel Board => _active!.Board;

    /// <summary>
    /// El PANEL FIJADO, a la izquierda de las pestañas y compartido por todas. Es del DOCUMENTO
    /// (se guarda en el mismo `.mboard`), no de una pestaña. Ver Board/PinnedDock.
    /// </summary>
    private readonly PinnedDock _dock = new();

    /// <summary>La vista del panel: UNA sola, creada con la ventana, hermana de BoardHost.</summary>
    private readonly BoardView _dockView;

    /// <summary>"Correr todo una vez": coordina la largada sincronizada. Ver Board/RunOnce.</summary>
    private readonly RunOnce _runOnce = new();

    private void RunAllOnce() => _runOnce.Start(RunOnce.Scope(Board, _dock.Board));

    /// <summary>
    /// El sector seleccionado de TODA la app: el del panel o el de la pestaña activa. Hay uno
    /// solo (ver <see cref="OnBoardSelectionChanged"/>), así A/B, L, F y Ctrl+V saben a
    /// quién hablarle viva donde viva.
    /// </summary>
    private SectorNode? SelectedSector => _dock.Board.Selected ?? Board.Selected;

    #region Documento: UN archivo con TODAS las pestañas

    /// <summary>
    /// El `.mboard` de la ventana, o null si todavía no se guardó en ninguno. Es del DOCUMENTO y
    /// no de cada pestaña: el archivo guarda todas las pestañas juntas (decisión del usuario:
    /// un archivo por pestaña era el modelo equivocado). Dos archivos a la vez = dos ventanas.
    /// </summary>
    private string? _filePath;

    /// <summary>
    /// El documento como estaba al abrirlo o guardarlo, normalizado y SIN la pestaña activa (ver
    /// <see cref="BoardStore.ReadSnapshot"/>). Sin archivo, es el documento EN BLANCO (una
    /// pestaña vacía con el nombre por defecto): así "¿hay algo que perder?" es la MISMA
    /// comparación con y sin archivo. Contra esto se pinta el "•" del título.
    /// </summary>
    private string _savedSnapshot = string.Empty;

    private bool _isModified;

    /// <summary>
    /// Refresca las marcas "•" (título y pestañas). Por polling y no por eventos por la misma
    /// razón por la que el aviso de cierre no usa un flag "dirty" (ver BoardStore): observar cada
    /// mutación posible es garantía de que alguna se escapa. Serializar unos boards de 8 sectores
    /// cada medio segundo cuesta microsegundos.
    /// </summary>
    private readonly DispatcherTimer _modifiedRefresh;

    private List<TabData> CurrentTabs() => _tabs.Select(t => t.ToData()).ToList();

    private DockData? CurrentDock() => _dock.ToData();

    /// <summary>
    /// El documento en la forma de COMPARAR (sin pestaña activa). Un solo lugar que junta todo lo
    /// que el archivo guarda —pestañas, panel, intervalo del slideshow—: si cada comparación
    /// armara su propia lista, alcanzaría con que una se olvide de un campo para que la "•" mienta.
    /// </summary>
    private string SerializeDocument() =>
        BoardStore.Serialize(CurrentTabs(), CurrentDock(), null, _slideshowSeconds, Media.Comfy.ComfyFieldPicks.Current);

    /// <param name="startupFile">
    /// El archivo a abrir al arrancar: viene del doble click en Explorer (el shell nos pasa el
    /// path como argumento). Si no hay ninguno, la app arranca con un documento VACÍO.
    ///
    /// ⚠ NO se restaura ninguna sesión anterior, y es deliberado. Ver la sección
    /// "Arranque limpio" del CLAUDE.md antes de agregar nada parecido.
    /// </param>
    public MainWindow(string? startupFile = null)
    {
        InitializeComponent();

        // El panel ANTES que cualquier documento: abrir uno (arranque por doble click) ya puede
        // traer sectores fijados.
        _dockView = new BoardView(_dock.Board);
        DockHost.Children.Add(_dockView);
        WireBoard(_dock.Board);
        // Cerrar (✕) el último sector del panel lo esconde en el acto. Vaciarlo con ⏏ no pasa
        // por el layout: a ese lo esconde el refresco periódico (RefreshModified).
        _dock.Board.LayoutChanged += ApplyDockLayout;

        TabList.ItemsSource = _tabs;
        LoadBlankDocument();
        if (startupFile is not null) OpenPath(startupFile);

        ShowVersion();

        // El botón de asociar solo aparece si hace falta: una acción que se hace una vez en la
        // vida no merece ocupar espacio permanente en la barra.
        AssociateButton.Visibility = BoardFile.IsRegistered() ? Visibility.Collapsed : Visibility.Visible;

        NewButton.Click += (_, _) => NewDocument();
        NewTabButton.Click += (_, _) => AddTabToDocument();
        OpenButton.Click += (_, _) => OpenWithDialog();
        SaveButton.Click += (_, _) => Save();
        SaveAsButton.Click += (_, _) => SaveAs();
        DistributeButton.Click += (_, _) => Board.Distribute();
        RunOnceButton.Click += (_, _) => RunAllOnce();
        SlideshowButton.Click += (_, _) => ToggleSlideshow();
        SlowerButton.Click += (_, _) => SetSpeed(PlaybackSpeed.Slower(SectorNode.GlobalRate));
        FasterButton.Click += (_, _) => SetSpeed(PlaybackSpeed.Faster(SectorNode.GlobalRate));
        SpeedButton.Click += (_, _) => SetSpeed(PlaybackSpeed.Normal);
        SyncSpeedUi();
        HelpList.ItemsSource = ShortcutHelp;
        AssociateButton.Click += (_, _) => Associate();

        // La tira desborda desplazándose: la rueda del mouse la mueve en horizontal (la barra
        // de scroll está oculta, ver el XAML).
        TabScroller.PreviewMouseWheel += (_, e) =>
        {
            TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        };

        _modifiedRefresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _modifiedRefresh.Tick += (_, _) => RefreshModified();
        _modifiedRefresh.Start();

        // PreviewKeyDown y no KeyDown: si el foco quedó en un botón, el KeyDown de Espacio lo
        // consume el botón (lo interpreta como "apretarme") y el atajo nunca llega acá.
        PreviewKeyDown += OnPreviewKeyDown;
        // Al entrar en pantalla completa la barra desaparece: el Popup no puede quedar abierto
        // colgado de un ancla invisible.
        TopBar.IsVisibleChanged += (_, _) => { if (!TopBar.IsVisible) HelpPopup.IsOpen = false; };

        // Confirmar el renombre con un click en CUALQUIER otro lado, o al irse a otra ventana.
        // Ver OnWindowPreviewMouseDown: el LostKeyboardFocus de la caja NO alcanza.
        PreviewMouseDown += OnWindowPreviewMouseDown;
        Deactivated += (_, _) => CommitPendingRename();

        Closing += OnClosing;

        // Campos de ComfyUI fijados (lista del DOCUMENTO, la cambia el explorador): rearmar la tira de
        // cada sector y la "•". ⚠ MainWindow vive lo que el proceso: es el único suscriptor permanente
        // del evento estático (ver ComfyFieldPicks). Las vistas NO se cuelgan: se recorren.
        Media.Comfy.ComfyFieldPicks.Changed += (_, _) =>
        {
            Controls.SectorView.RefreshComfyFields(this);
            RefreshModified();
        };
    }

    /// <summary>
    /// Reemplaza TODAS las pestañas por las de un documento. Lo usan "Nuevo", "Abrir" y el
    /// arranque. Las pestañas viejas se liberan por el camino que no bloquea (cada player se
    /// detiene en otro hilo, VlcEngine.Release).
    ///
    /// Las nuevas nacen TODAS en segundo plano y recién después se muestra la activa: sus clips
    /// quedan pendientes y arrancan cuando su pestaña tiene una superficie visible. Abrir un
    /// archivo de ocho pestañas pone a decodificar UNA, no ocho.
    /// </summary>
    private void ReplaceDocument(IReadOnlyList<TabData> tabs, int activeTab, DockData? dock)
    {
        // El panel PRIMERO: ReplaceRoot le selecciona un sector (Replace lo limpia enseguida), y
        // hacerlo antes de armar las pestañas deja la selección donde tiene que quedar — en la
        // pestaña activa.
        _dock.Replace(dock);
        ApplyDockLayout();

        foreach (var old in _tabs.ToList()) RemoveTabView(old);
        _tabs.Clear();
        _active = null;

        foreach (var data in tabs)
        {
            var tab = AddTab(data.Name);
            tab.Board.ReplaceRoot(data.Root);
            tab.Board.MasterVolume = data.MasterVolume;
        }

        SwitchTo(_tabs[Math.Clamp(activeTab, 0, _tabs.Count - 1)]);
    }

    /// <summary>Documento en blanco: sin archivo, una pestaña vacía con el nombre por defecto.</summary>
    private void LoadBlankDocument()
    {
        // "Nuevo" también vacía el panel: es parte del documento, no de la ventana.
        _dock.Replace(null);
        ApplyDockLayout();

        foreach (var old in _tabs.ToList()) RemoveTabView(old);
        _tabs.Clear();
        _active = null;
        SwitchTo(AddTab(BoardTab.NextDefaultName([])));

        // El intervalo es del documento: "Nuevo" vuelve al de por defecto.
        SetSlideshowSeconds(Slideshow.DefaultSeconds);
        // Los campos de ComfyUI fijados también: un documento nuevo no tiene ninguno.
        Media.Comfy.ComfyFieldPicks.Set([]);

        _filePath = null;
        _savedSnapshot = SerializeDocument();
        foreach (var tab in _tabs) tab.SavedSnapshot = BoardStore.SerializeTab(tab.ToData());
        RefreshModified();
    }

    /// <summary>
    /// El documento quedó igual a <paramref name="path"/> (recién abierto o recién guardado): ese
    /// pasa a ser su archivo y la foto contra la que se miden los cambios. La foto se toma
    /// LEYENDO el archivo (no serializando la memoria): la regla es comparar contra el archivo.
    /// </summary>
    private void MarkSaved(string path)
    {
        _filePath = path;
        var snapshot = BoardStore.ReadSnapshot(path);
        _savedSnapshot = snapshot?.Document ?? SerializeDocument();
        for (var i = 0; i < _tabs.Count; i++)
            _tabs[i].SavedSnapshot = snapshot is not null && i < snapshot.Tabs.Count ? snapshot.Tabs[i] : null;
        RefreshModified();
    }

    private void RefreshModified()
    {
        foreach (var tab in _tabs) tab.RefreshModified();
        _isModified = SerializeDocument() != _savedSnapshot;
        UpdateTitle();

        // ⏏ sobre el último sector del panel lo vacía sin pasar por ningún evento de layout:
        // este refresco periódico es el que lo esconde (medio segundo de demora, sin costo).
        ApplyDockLayout();
    }

    /// <summary>
    /// ¿Cerrar / "Nuevo" / "Abrir" perdería trabajo?
    ///  · documento con archivo → se compara contra el archivo EN DISCO;
    ///  · documento sin archivo → si difiere del documento en blanco, nunca se guardó.
    /// Un documento en blanco no tiene nada que perder: preguntar ahí sería puro ruido, y un
    /// aviso que salta cuando no hace falta es un aviso que el usuario aprende a ignorar.
    /// </summary>
    private bool HasUnsavedWork() =>
        _filePath is null
            ? SerializeDocument() != _savedSnapshot
            : !BoardStore.MatchesFile(_filePath, CurrentTabs(), CurrentDock(), _slideshowSeconds, Media.Comfy.ComfyFieldPicks.Current);

    /// <summary>
    /// Pregunta UNA vez, por el archivo entero, antes de perder trabajo. Devuelve false si el
    /// usuario decidió NO seguir. Ya no hay avisos por pestaña: quitar una pestaña no pregunta
    /// (es un cambio sin guardar más), así que el único momento de perder algo es este.
    ///
    /// Cubre los DOS casos (con y sin archivo), y cubrir el segundo es lo que hace seguro no
    /// tener sesión: sin él, sacar la restauración de sesión habría cambiado "te restaura cosas
    /// que no pediste" por "te pierde cosas sin avisar", que es estrictamente peor.
    /// </summary>
    private bool ConfirmDiscardChanges()
    {
        if (!HasUnsavedWork()) return true;

        var question = _filePath is { } file
            ? $"\"{Path.GetFileNameWithoutExtension(file)}\" tiene cambios sin guardar.\n\n¿Guardarlos antes de seguir?"
            : "Estos boards no están guardados en ningún archivo.\n\n¿Guardarlos antes de seguir?";

        return MessageBox.Show(question, "Ampz MediaBoard", MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => Save(),
            MessageBoxResult.No => true,
            _ => false, // Cancelar: todo queda como estaba.
        };
    }

    #endregion

    #region Pestañas

    /// <summary>
    /// Crea una pestaña con un board vacío, en SEGUNDO PLANO. Quien la quiera visible llama a
    /// <see cref="SwitchTo"/>. Nacer suspendida no es un detalle: si se le carga un board antes
    /// de mostrarla (abrir un archivo de varias pestañas), sus clips quedan pendientes hasta que
    /// la pestaña tenga una superficie visible donde dibujar.
    /// </summary>
    private BoardTab AddTab(string name)
    {
        var tab = new BoardTab(name);
        WireBoard(tab.Board);
        tab.Deactivate();
        _tabs.Add(tab);
        BoardHost.Children.Add(tab.View);
        return tab;
    }

    /// <summary>Ctrl+T / "+": una pestaña más EN el archivo. Es un cambio sin guardar.</summary>
    private void AddTabToDocument()
    {
        SwitchTo(AddTab(BoardTab.NextDefaultName(_tabs.Select(t => t.Name))));
        RefreshModified();
    }

    /// <summary>
    /// Libera una pestaña y saca su vista. Board ANTES que vista: el board desengancha cada
    /// player de su VideoView y los detiene en paralelo (VlcEngine.Release); recién después se
    /// destruyen las ventanas nativas. Mismo orden que ReplaceRoot → Rebuild.
    /// </summary>
    private void RemoveTabView(BoardTab tab)
    {
        tab.Dispose();
        BoardHost.Children.Remove(tab.View);
    }

    /// <summary>
    /// Cambia de pestaña. Tiene que sentirse INSTANTÁNEO, y lo es porque no reconstruye nada:
    /// la saliente se pausa y se colapsa, la entrante se hace visible y reanuda lo que estaba
    /// reproduciendo. Ningún archivo se reabre. Ver BoardTab.Activate/Deactivate.
    /// </summary>
    /// <param name="bySlideshow">
    /// true SOLO desde el temporizador del slideshow. Cualquier OTRO cambio de pestaña (click,
    /// Ctrl+Tab, Ctrl+1…9, Ctrl+T/W, arrastrar, Nuevo/Abrir) es manual y lo DETIENE: se cuelga
    /// acá, del único camino de activación, para que ningún gesto nuevo se olvide de pararlo.
    /// Volver a clickear la pestaña que ya está activa no es un cambio y no lo para.
    /// </param>
    private void SwitchTo(BoardTab tab, bool bySlideshow = false)
    {
        if (ReferenceEquals(_active, tab)) return;
        if (!bySlideshow) StopSlideshow();

        var clock = DiagLog.Enabled ? System.Diagnostics.Stopwatch.StartNew() : null;

        // La saliente PRIMERO: así nunca hay dos pestañas decodificando a la vez, ni siquiera
        // durante el cambio.
        var previous = _active;
        _active = tab;
        previous?.Deactivate();

        tab.Activate();

        // UNA selección en toda la app: cambiar de pestaña es ir a trabajar en ELLA, así que el
        // panel suelta la suya y la pestaña recupera la que tenía. El panel en sí NO se toca:
        // ni se pausa, ni se congela, ni se reconstruye (vive fuera de las pestañas).
        _dock.Board.ClearSelection();
        tab.Board.EnsureSelection();

        // El slider de volumen general es UNO solo en la barra y actúa sobre la pestaña ACTIVA:
        // se re-apunta al board entrante y así muestra SU valor (cada board tiene el suyo).
        MasterVolumePanel.DataContext = tab.Board;

        // Con la tira desbordada, la pestaña activa puede estar fuera de la vista (Ctrl+Tab
        // hacia una del final). Se trae a la vista después del layout, cuando ya tiene posición.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            (TabList.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement)?.BringIntoView();

            // Prioridad Loaded corre DESPUÉS de las de Render: para acá el layout de la pestaña
            // nueva ya se hizo. Es el costo del cambio tal como lo paga el hilo de UI. Ver DiagLog.
            if (clock is not null) DiagLog.Write($"switch {clock.ElapsedMilliseconds}");
        });
    }

    /// <summary>
    /// Quita una pestaña del archivo, SIN preguntar: sus boards siguen en el archivo hasta que
    /// guardes, así que no se pierde nada que "No guardar" no pueda devolver — queda como un
    /// cambio sin guardar más, y el aviso del ARCHIVO lo cubre al cerrar. Si era la última,
    /// queda una vacía en su lugar.
    /// </summary>
    private void CloseTab(BoardTab tab)
    {
        if (_tabs.Count == 1)
        {
            SwitchTo(AddTab(BoardTab.NextDefaultName([])));
        }
        else if (ReferenceEquals(tab, _active))
        {
            // La de la derecha, o la de la izquierda si era la última: como un navegador.
            var i = _tabs.IndexOf(tab);
            SwitchTo(_tabs[i + 1 < _tabs.Count ? i + 1 : i - 1]);
        }

        _tabs.Remove(tab);
        RemoveTabView(tab);
        RefreshModified();
    }

    private void CycleTab(int step)
    {
        var i = _tabs.IndexOf(_active!);
        SwitchTo(_tabs[((i + step) % _tabs.Count + _tabs.Count) % _tabs.Count]);
    }

    /// <summary>Ctrl+1..8 van a esa pestaña; Ctrl+9 a la ÚLTIMA, como en cualquier navegador.</summary>
    private void JumpToTab(int number)
    {
        if (number == 9) SwitchTo(_tabs[^1]);
        else if (number <= _tabs.Count) SwitchTo(_tabs[number - 1]);
    }

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BoardTab tab) SwitchTo(tab);
    }

    private void OnTabCloseClick(object sender, RoutedEventArgs e)
    {
        // Handled: el Click del × BURBUJEA hasta el botón de la pestaña, que lo tomaría como
        // "activar" una pestaña que acabamos de cerrar.
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is BoardTab tab && _tabs.Contains(tab)) CloseTab(tab);
    }

    /// <summary>Click del medio sobre una pestaña = cerrarla, como en cualquier navegador.</summary>
    private void OnTabMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        e.Handled = true;
        // En medio de un arrastre no se cierra nada: la pestaña arrastrada podría ser esa.
        if (_tabDrag is { Active: true }) return;
        if ((sender as FrameworkElement)?.DataContext is BoardTab tab && _tabs.Contains(tab)) CloseTab(tab);
    }

    #endregion

    #region Velocidad de reproducción global

    /// <summary>
    /// Cambia la velocidad de TODOS los clips de la app: la escribe en el valor global
    /// (<see cref="SectorNode.GlobalRate"/>, que leen los players nuevos al arrancar) y la empuja a
    /// cada sector existente — todas las pestañas, no solo la activa: las de fondo están pausadas,
    /// pero al volver tienen que sonar a la velocidad que se ve en la barra. Barato (un SetRate por
    /// sector). ⚠ Runtime: no pasa por SerializeDocument, así que no es un cambio sin guardar.
    /// </summary>
    private void SetSpeed(double rate)
    {
        SectorNode.GlobalRate = rate;
        foreach (var tab in _tabs)
            foreach (var sector in tab.Board.AllSectors) sector.ApplyRate();
        foreach (var sector in _dock.Board.AllSectors) sector.ApplyRate();
        DiagLog.Write($"speed {SectorNode.GlobalRate}");
        SyncSpeedUi();
    }

    private void SyncSpeedUi()
    {
        var rate = SectorNode.GlobalRate;
        SpeedLabel.Text = PlaybackSpeed.Label(rate);
        SpeedButton.Tag = rate != PlaybackSpeed.Normal ? "on" : null;
        SlowerButton.IsEnabled = rate > PlaybackSpeed.Steps[0];
        FasterButton.IsEnabled = rate < PlaybackSpeed.Steps[^1];
    }

    #endregion

    #region Slideshow (▶ en la barra / Ctrl+P)

    /// <summary>
    /// Intervalo del slideshow, del DOCUMENTO (se guarda en el `.mboard` solo si ≠ 10, ver
    /// Slideshow.SecondsOrNull). Cambiarlo es un cambio sin guardar como cualquier otro: lo ve la
    /// comparación contra el archivo (SerializeDocument), no un flag.
    /// </summary>
    private int _slideshowSeconds = Slideshow.DefaultSeconds;

    /// <summary>
    /// Corriendo o no. ⚠ Estado de RUNTIME: no viaja al archivo ni cuenta como cambio sin
    /// guardar (mirar un slideshow es mirar, como cambiar de pestaña).
    /// </summary>
    private bool _slideshowRunning;

    /// <summary>Cuándo toca la próxima pestaña, en Environment.TickCount64 (reloj de pared, sin saltos).</summary>
    private long _slideshowDeadline;

    /// <summary>
    /// UN timer que hace las dos cosas: refresca la cuenta regresiva y, al llegar a cero, cambia
    /// de pestaña. 200 ms alcanza para que el "7s" no se atrase a ojo, y el cambio se decide
    /// contra el deadline (no contando ticks): un tick demorado no estira el intervalo.
    /// Prioridad Normal: Background lo dejaría morir de hambre mientras VLC decodifica.
    /// </summary>
    private DispatcherTimer? _slideshowTimer;

    private void ToggleSlideshow()
    {
        if (_slideshowRunning) StopSlideshow();
        else StartSlideshow();
    }

    private void StartSlideshow()
    {
        // Un intervalo a medio tipear se confirma primero: arrancar con el valor viejo y que el
        // campo diga otro sería mentirle al que acaba de escribirlo.
        CommitSlideshowInterval();

        if (_slideshowTimer is null)
        {
            _slideshowTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(200) };
            _slideshowTimer.Tick += (_, _) => OnSlideshowTick();
        }

        _slideshowRunning = true;
        // ANTES del primer cambio: el Ken Burns de cada pestaña que entra dura el intervalo.
        AmpzMediaBoard.Controls.SectorView.SlideshowIntervalSeconds = _slideshowSeconds;
        DiagLog.Write($"slideshow start {_slideshowSeconds}");
        RestartSlideshowCountdown();
        _slideshowTimer.Start();
        SyncSlideshowUi();
    }

    private void StopSlideshow()
    {
        if (!_slideshowRunning) return;
        _slideshowRunning = false;
        _slideshowTimer?.Stop();
        AmpzMediaBoard.Controls.SectorView.SlideshowIntervalSeconds = null;
        DiagLog.Write("slideshow stop");
        SyncSlideshowUi();
    }

    private void RestartSlideshowCountdown() =>
        _slideshowDeadline = Environment.TickCount64 + _slideshowSeconds * 1000L;

    private void OnSlideshowTick()
    {
        if (!_slideshowRunning) return;

        var remaining = _slideshowDeadline - Environment.TickCount64;
        if (remaining <= 0)
        {
            // Arrastrando o renombrando una pestaña, el cambio se POSTERGA una vuelta entera:
            // cambiar de pestaña por debajo de un arrastre activa otra que no es la que tenés en
            // la mano, y con la caja de renombrar abierta dejaría el texto sin confirmar en una
            // pestaña que ya no se ve. No se detiene: soltar o confirmar y sigue solo.
            if (_tabDrag is not { Active: true } && _renameBox is null && _tabs.Count > 1)
            {
                var next = _tabs[Slideshow.NextIndex(_tabs.IndexOf(_active!), _tabs.Count)];
                DiagLog.Write($"slideshow next {_tabs.IndexOf(next)}");
                SwitchTo(next, bySlideshow: true);
            }
            RestartSlideshowCountdown();
            remaining = _slideshowDeadline - Environment.TickCount64;
        }

        SlideshowCountdown.Text = Slideshow.CountdownText(remaining);
    }

    /// <summary>
    /// Pinta botón y cuenta regresiva. El botón NO es un ToggleButton: el estado lo decide este
    /// código (lo paran Esc y los cambios manuales), y un toggle que se da vuelta solo al click
    /// tendría que pelear con eso. Mismo criterio que el ⇄ del sector.
    /// </summary>
    private void SyncSlideshowUi()
    {
        SlideshowGlyph.Text = _slideshowRunning ? "⏸" : "▶";
        SlideshowLabel.Text = _slideshowRunning ? " Detener" : " Slideshow";
        SlideshowButton.Tag = _slideshowRunning ? "on" : null;
        System.Windows.Automation.AutomationProperties.SetName(SlideshowButton, _slideshowRunning ? "Detener slideshow" : "Arrancar slideshow");
        SlideshowCountdown.Visibility = _slideshowRunning ? Visibility.Visible : Visibility.Collapsed;
        if (_slideshowRunning) SlideshowCountdown.Text = Slideshow.CountdownText(_slideshowDeadline - Environment.TickCount64);
    }

    /// <summary>
    /// Fija el intervalo (abrir un archivo, "Nuevo", o el campo confirmado) y lo refleja en el
    /// campo. Con el slideshow corriendo, la cuenta arranca de nuevo con el valor nuevo: seguir
    /// contando el viejo haría que el cambio "no ande" hasta la próxima vuelta.
    /// </summary>
    private void SetSlideshowSeconds(int seconds)
    {
        var clamped = Slideshow.Clamp(seconds);
        var changed = clamped != _slideshowSeconds;
        _slideshowSeconds = clamped;
        SlideshowIntervalBox.Text = clamped.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (changed && _slideshowRunning)
        {
            AmpzMediaBoard.Controls.SectorView.SlideshowIntervalSeconds = clamped;
            RestartSlideshowCountdown();
            SyncSlideshowUi();
        }
    }

    /// <summary>
    /// Confirma lo tipeado en el campo. Basura (vacío, letras) vuelve al valor que había, igual
    /// que el renombre de pestaña con un nombre vacío: confirmar basura casi siempre es un accidente.
    /// </summary>
    private void CommitSlideshowInterval()
    {
        SetSlideshowSeconds(Slideshow.TryParse(SlideshowIntervalBox.Text, out var seconds) ? seconds : _slideshowSeconds);
        RefreshModified();
    }

    private void OnSlideshowIntervalKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                CommitSlideshowInterval();
                FocusBoard();
                e.Handled = true;
                break;
            case Key.Escape:
                SetSlideshowSeconds(_slideshowSeconds);   // descarta lo tipeado
                FocusBoard();
                e.Handled = true;
                break;
        }
    }

    private void OnSlideshowIntervalLostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitSlideshowInterval();

    #endregion

    #region Panel fijado

    /// <summary>
    /// Engancha un board (una pestaña o el panel) a la coordinación que CRUZA boards: fijar /
    /// desfijar, el alcance del solo, y la selección única de la app.
    /// </summary>
    private void WireBoard(BoardViewModel board)
    {
        board.PropertyChanged += OnBoardSelectionChanged;
        board.PinRequested += OnPinRequested;
        board.SoloRequested += sector => _dock.Solo(sector, Board);
    }

    /// <summary>
    /// 📌 en una cabecera: desde una pestaña FIJA, desde el panel DESFIJA (vuelve a la pestaña
    /// activa). Las dos cosas son cambios sin guardar: el panel vive en el archivo.
    /// </summary>
    private void OnPinRequested(BoardViewModel board, SectorNode sector)
    {
        if (board.IsDock) _dock.Unpin(sector, Board);
        else _dock.Pin(board, sector);

        ApplyDockLayout();
        RefreshModified();
    }

    /// <summary>
    /// UNA sola selección en toda la app. Seleccionar en el panel deselecciona la pestaña activa
    /// y viceversa; si no, habría dos sectores "seleccionados" y Espacio no sabría a cuál darle
    /// play. Solo cuenta la pestaña ACTIVA: las de fondo seleccionan su primer sector al cargar
    /// un archivo, y eso no le puede robar la selección al panel.
    /// </summary>
    private void OnBoardSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BoardViewModel.Selected)) return;
        if (sender is not BoardViewModel { Selected: not null } board) return;

        if (ReferenceEquals(board, _dock.Board)) _active?.Board.ClearSelection();
        else if (ReferenceEquals(board, _active?.Board)) _dock.Board.ClearSelection();
    }

    private bool _dockShown;
    private double _appliedDockWidth = double.NaN;

    /// <summary>El usuario está arrastrando el divisor del panel: el refresco no le pisa las columnas.</summary>
    private bool _dockDragging;

    /// <summary>
    /// Columnas del área de boards según el panel: sin contenido, divisor y panel miden CERO (el
    /// panel se esconde entero); con contenido, pestañas y panel son proporciones del ancho.
    /// Solo reescribe si algo cambió: lo llama el refresco de cada medio segundo.
    /// </summary>
    private void ApplyDockLayout()
    {
        if (_dockDragging) return;

        var show = _dock.HasContent;
        if (show == _dockShown && (!show || _appliedDockWidth == _dock.Width)) return;
        _dockShown = show;
        _appliedDockWidth = _dock.Width;

        DockSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // Hacerlo Visible es lo que arranca los clips pendientes del panel (abiertos desde un
        // archivo o recién fijados): SectorView espera a una superficie VISIBLE (bug #1).
        DockHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show)
        {
            TabsColumn.Width = new GridLength(1 - _dock.Width, GridUnitType.Star);
            DockSplitterColumn.Width = new GridLength(6);
            DockColumn.Width = new GridLength(_dock.Width, GridUnitType.Star);
        }
        else
        {
            TabsColumn.Width = new GridLength(1, GridUnitType.Star);
            DockSplitterColumn.Width = new GridLength(0);
            DockColumn.Width = new GridLength(0);
        }
    }

    /// <summary>La pestaña que se congeló al empezar el arrastre: es a ELLA a la que hay que descongelar.</summary>
    private BoardTab? _dockDragTab;

    /// <summary>
    /// Arrastrar el divisor del panel cambia el ancho de los DOS lados, así que mueve las ventanas
    /// nativas de los dos: se congela la pestaña activa Y el panel. Mismo arreglo que el splitter
    /// interno de un board (ver "Arrastrar un divisor CONGELA los sectores" en el CLAUDE.md).
    /// </summary>
    private void OnDockSplitterDragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _dockDragging = true;
        _dockDragTab = _active;
        _dockDragTab?.View.BeginExternalResize();
        _dockView.BeginExternalResize();
    }

    /// <summary>
    /// ⚠ DragCompleted llega TAMBIÉN al cancelar con Esc: descongelar colgado de acá garantiza
    /// que nunca quede nada pausado y en negro. El ancho se guarda como PROPORCIÓN.
    /// </summary>
    private void OnDockSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _dockDragging = false;
        _dockView.EndExternalResize();
        _dockDragTab?.View.EndExternalResize();
        _dockDragTab = null;

        var tabs = TabsColumn.Width.Value;
        var dock = DockColumn.Width.Value;
        if (tabs + dock > 0) _dock.Width = dock / (tabs + dock);
        _appliedDockWidth = double.NaN; // fuerza a reescribir las columnas con el ancho saneado
        ApplyDockLayout();
        RefreshModified();
    }

    #endregion

    #region Reordenar pestañas (arrastre y Ctrl+Shift+RePág/AvPág)

    /// <summary>
    /// Mueve una pestaña de lugar en la tira. Es LA operación de reordenar: la usan el arrastre y
    /// el teclado, y la regla vive en <see cref="TabOrder.Move"/> (probada en BoardProbe).
    ///
    /// ⚠ Barato a propósito: cambia el orden de <see cref="_tabs"/> y nada más. Ni una BoardView
    /// se mueve en BoardHost, ni un sector se entera, ni VLC abre nada — ningún clip parpadea.
    /// La pestaña activa sigue siendo el MISMO objeto (<see cref="_active"/> es una referencia,
    /// no un índice), así que "cuál está activa" sobrevive al movimiento sin hacer nada; al
    /// guardar, ActiveTab sale de IndexOf y apunta a la misma pestaña en su lugar nuevo.
    ///
    /// Es un cambio sin guardar: el orden del array Tabs del archivo ES el orden de la tira. No
    /// hace falta marcarlo a mano: la "•" sale de COMPARAR contra el archivo, así que volver al
    /// orden original la apaga sola.
    /// </summary>
    private bool MoveTab(int from, int to)
    {
        if (!TabOrder.Move(_tabs, from, to)) return false;
        DiagLog.Write($"move {from} {to}");
        RefreshModified();
        return true;
    }

    /// <summary>Ctrl+Shift+RePág / AvPág: la pestaña activa un lugar a la izquierda / derecha, sin dar la vuelta.</summary>
    private void MoveActiveTab(int step)
    {
        var tab = _active!;
        var i = _tabs.IndexOf(tab);
        if (!MoveTab(i, i + step)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            (TabList.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement)?.BringIntoView());
    }

    /// <summary>
    /// Un arrastre de pestaña, desde que se aprieta hasta que se suelta. Dos fases: ARMADO (botón
    /// apretado, todavía por debajo del umbral: un click normal) y ACTIVO (superó el umbral: la
    /// lista tiene el mouse y la pestaña sigue al cursor).
    /// </summary>
    private sealed class TabDrag(BoardTab tab, int originalIndex, double pressX, double grabOffset)
    {
        public BoardTab Tab { get; } = tab;

        /// <summary>Dónde estaba al empezar. Esc y la pérdida de captura la devuelven acá.</summary>
        public int OriginalIndex { get; } = originalIndex;

        public double PressX { get; } = pressX;

        /// <summary>A cuántos px del borde izquierdo de la pestaña se agarró: la pestaña sigue al mouse sin "saltar".</summary>
        public double GrabOffset { get; } = grabOffset;

        public bool Active { get; set; }
    }

    private TabDrag? _tabDrag;

    /// <summary>
    /// Mouse Capture + MouseMove, NO DragDrop.DoDragDrop. El arrastre nunca sale de la ventana, y
    /// el DataObject de WPF envuelve lo que le metas en COM para cruzar procesos: es la
    /// herramienta equivocada para un objeto vivo (mismo motivo que SectorView._dragSource).
    /// Además DoDragDrop es bloqueante y no da el seguimiento píxel a píxel que hace falta para
    /// que la pestaña siga al cursor.
    ///
    /// Acá solo se ARMA. No se captura nada ni se marca Handled: si el mouse no se mueve más
    /// que el umbral, esto es un click y tiene que seguir siéndolo (activar, doble click para
    /// renombrar).
    /// </summary>
    private void OnTabPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _tabDrag = null;

        // El segundo click de un doble click es RENOMBRAR, nunca un arrastre.
        if (e.ClickCount != 1) return;

        // El × y la caja de renombrar no son asas: apretar el × es cerrar, y en la caja el mouse
        // selecciona texto. Mismo chequeo que OnTabDoubleClick para el ×.
        if (e.OriginalSource is DependencyObject source &&
            (FindAncestor<TextBox>(source) is not null ||
             (FindAncestor<Button>(source) is { } button && !ReferenceEquals(button, sender)))) return;

        if ((sender as FrameworkElement)?.DataContext is not BoardTab { IsRenaming: false } tab || !_tabs.Contains(tab)) return;
        if (TabList.ItemContainerGenerator.ContainerFromItem(tab) is not FrameworkElement container) return;

        _tabDrag = new TabDrag(tab, _tabs.IndexOf(tab), e.GetPosition(TabList).X, e.GetPosition(container).X);
    }

    private void OnTabListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDrag is not { } drag) return;

        if (!drag.Active)
        {
            // Se soltó sin que nos enteráramos (el botón se soltó fuera de la ventana, por ej.).
            if (e.LeftButton != MouseButtonState.Pressed) { _tabDrag = null; return; }

            // Solo el eje X: la tira es horizontal, y un temblor vertical no es intención de mover.
            if (Math.Abs(e.GetPosition(TabList).X - drag.PressX) < SystemParameters.MinimumHorizontalDragDistance) return;

            // La lista le roba la captura al botón de la pestaña: el botón deja de estar
            // "apretado" y al soltar NO dispara Click. Ver el XAML sobre por qué la lista y no
            // la pestaña.
            // ⚠ Active ANTES de capturar: CaptureMouse levanta un MouseMove sintético DENTRO de
            // la llamada, que reentra en este handler. Con Active todavía en false, el arrastre
            // "arrancaba" dos veces (visto en el DiagLog: dos líneas `tabdrag start`).
            drag.Active = true;
            if (!TabList.CaptureMouse()) { _tabDrag = null; return; }

            // Decisión: la arrastrada pasa a ser la ACTIVA al empezar (como Chrome), no al
            // soltar. Mientras la movés estás mirando SU board, que es lo que estás acomodando; y
            // el cambio de pestaña es instantáneo (nada se reconstruye), así que no hay costo en
            // hacerlo ya. Activarla al soltar dejaría una pestaña "en la mano" que no es la que
            // se ve debajo, y el que suelta en el mismo lugar esperaría haberla seleccionado igual.
            SwitchTo(drag.Tab);
            DiagLog.Write($"tabdrag start {drag.OriginalIndex}");
        }

        FollowPointer(drag, e.GetPosition(TabList).X);
        e.Handled = true;
    }

    /// <summary>
    /// La pestaña arrastrada sigue al cursor (TranslateTransform, sin tocar el layout) y las
    /// demás se corren a medida que las cruza: se REORDENA EN VIVO, como en un navegador. Se
    /// eligió eso y no un indicador de inserción porque lo que ves durante el arrastre es
    /// exactamente lo que queda al soltar — no hay que imaginar dónde cae.
    /// </summary>
    private void FollowPointer(TabDrag drag, double pointerX)
    {
        var index = _tabs.IndexOf(drag.Tab);
        if (index < 0 || Container(drag.Tab) is not { } container) return;

        // Dónde QUIERE estar la pestaña: bajo el cursor, conservando el punto de agarre.
        var width = container.ActualWidth;
        var wanted = pointerX - drag.GrabOffset;

        // ⚠ El orden se decide con la posición SIN recortar, y solo el DIBUJO se recorta a la
        // tira. La tira mide exactamente lo que sus pestañas (no se estira), así que recortada
        // la pestaña nunca llegaba a cruzar la mitad de la última: se vio en la prueba, el
        // arrastre hasta el final se quedaba en el anteúltimo lugar. Sin recortar, llevar el
        // mouse más allá del borde la manda al extremo, como en un navegador.
        var target = TabOrder.DropIndex(Slots(), index, wanted + width / 2);
        var left = Math.Clamp(wanted, 0, Math.Max(0, TabList.ActualWidth - width));
        if (target != index)
        {
            MoveTab(index, target);
            // Layout YA, y solo es la tira: sin esto la pestaña se dibujaría un cuadro con la
            // posición vieja de su lugar y se vería un salto. BoardHost no queda invalidado por
            // un Move de la tira, así que esta pasada no toca ninguna BoardView.
            TabList.UpdateLayout();
            container = Container(drag.Tab) ?? container;
        }

        // El contenedor puede ser otro después del Move (el panel es libre de regenerarlo):
        // se le pone el transform al que hay AHORA y se sube por encima de sus vecinas.
        Panel.SetZIndex(container, 1);
        if (container.RenderTransform is not System.Windows.Media.TranslateTransform shift)
            container.RenderTransform = shift = new System.Windows.Media.TranslateTransform();
        shift.X = left - SlotLeft(container);
    }

    private void OnTabListPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_tabDrag is not { } drag) return;
        if (!drag.Active)
        {
            // Nunca superó el umbral: era un click, y el Click del botón lo atiende.
            _tabDrag = null;
            return;
        }

        e.Handled = true;
        EndTabDrag(commit: true);
    }

    /// <summary>
    /// La lista perdió el mouse sin que lo soltáramos nosotros: Alt+Tab, un diálogo, otra app
    /// que lo tomó. Se CANCELA (vuelve al orden original): no sabemos dónde quería soltar.
    /// ⚠ LostMouseCapture BURBUJEA: también llega el del botón de la pestaña cuando la lista
    /// le roba la captura al empezar. Solo cuenta el de la lista misma.
    /// </summary>
    private void OnTabListLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, TabList)) return;
        if (_tabDrag is { Active: true }) EndTabDrag(commit: false);
    }

    /// <summary>
    /// Termina el arrastre. El orden ya se aplicó EN VIVO: soltar no mueve nada, y cancelar
    /// devuelve la pestaña a su lugar original. Soltar en el mismo lugar deja la colección
    /// igual que antes → la comparación contra el archivo da igual → no hay "•".
    /// </summary>
    private void EndTabDrag(bool commit)
    {
        if (_tabDrag is not { Active: true } drag) { _tabDrag = null; return; }

        // PRIMERO se suelta el estado: la liberación de la captura de más abajo dispara
        // LostMouseCapture, que así encuentra el arrastre ya terminado y no lo "cancela".
        _tabDrag = null;

        if (!commit) MoveTab(_tabs.IndexOf(drag.Tab), drag.OriginalIndex);

        foreach (var tab in _tabs)
        {
            if (Container(tab) is not { } container) continue;
            Panel.SetZIndex(container, 0);
            container.ClearValue(RenderTransformProperty);
        }

        if (ReferenceEquals(Mouse.Captured, TabList)) TabList.ReleaseMouseCapture();
        RefreshModified();
        DiagLog.Write($"tabdrag {(commit ? "drop" : "cancel")} {drag.OriginalIndex} {_tabs.IndexOf(drag.Tab)}");
    }

    private FrameworkElement? Container(BoardTab tab) =>
        TabList.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;

    /// <summary>
    /// Izquierda del LUGAR de una pestaña en la tira, sin el transform del arrastre (GetOffset
    /// no lo incluye; TranslatePoint sí, y devolvería dónde está dibujada, no su lugar).
    /// </summary>
    private static double SlotLeft(FrameworkElement container) =>
        System.Windows.Media.VisualTreeHelper.GetOffset(container).X;

    private List<(double Left, double Width)> Slots() =>
        _tabs.Select(t => Container(t) is { } c ? (SlotLeft(c), c.ActualWidth) : (0d, 0d)).ToList();

    #endregion

    #region Renombrar pestañas (doble click)

    /// <summary>
    /// Doble click sobre la pestaña = renombrarla en línea. El primer click ya la activó (Click
    /// del botón), así que siempre se renombra la que estás mirando.
    /// </summary>
    private void OnTabDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Un doble click sobre el × NO es renombrar: el MouseDoubleClick de WPF lo levanta el
        // botón de la pestaña aunque el × ya haya manejado el click — y el primer click cerró
        // esta pestaña, así que la del doble click puede ni existir.
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is { } button && !ReferenceEquals(button, sender)) return;
        if ((sender as FrameworkElement)?.DataContext is not BoardTab tab || !_tabs.Contains(tab)) return;

        e.Handled = true;
        tab.IsRenaming = true;
    }

    /// <summary>La caja aparece (IsRenaming) → se llena con el nombre actual, foco y todo seleccionado.</summary>
    private void OnRenameBoxVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box || !box.IsVisible || box.DataContext is not BoardTab tab) return;
        _renameBox = box;
        box.Text = tab.Name;
        // Diferido: el foco no prende sobre un elemento que todavía no terminó de hacerse visible.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            box.Focus();
            box.SelectAll();
        });
    }

    private void OnRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not BoardTab tab) return;
        switch (e.Key)
        {
            case Key.Enter:
                CommitRename(tab, box.Text);
                e.Handled = true;
                break;
            case Key.Escape:
                // Cancelar: se apaga la edición SIN tocar el nombre. El LostKeyboardFocus que
                // viene después ya encuentra IsRenaming en false y no confirma nada.
                _renameBox = null;
                tab.IsRenaming = false;
                FocusBoard();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Perder el foco (Tab, otro control) confirma, como en el Explorer.</summary>
    private void OnRenameBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && box.DataContext is BoardTab { IsRenaming: true } tab) CommitRename(tab, box.Text);
    }

    /// <summary>La caja de renombrar abierta, si hay una. La usa el click afuera para leer el texto.</summary>
    private TextBox? _renameBox;

    /// <summary>
    /// Un click FUERA de la caja confirma el renombre ("perder el foco" del pedido).
    ///
    /// ⚠ No alcanza con el LostKeyboardFocus de la caja, y se vio en la prueba: en WPF un click
    /// sobre algo NO enfocable (el fondo de un sector, la tira, casi todo el board) no mueve el
    /// foco de teclado. La caja se quedaba abierta con el texto nuevo sin confirmar, y el
    /// próximo atajo iba a parar a ella. Preview y sin Handled: el click sigue su camino (si
    /// era sobre otra pestaña, además la activa).
    /// </summary>
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // El campo del intervalo del slideshow tiene el MISMO problema (un click en algo no
        // enfocable no le saca el foco): un click afuera confirma y devuelve el foco al board,
        // si no el Espacio siguiente se escribiría en el campo en vez de dar play.
        if (SlideshowIntervalBox.IsKeyboardFocusWithin &&
            !(e.OriginalSource is DependencyObject clicked && ReferenceEquals(FindAncestor<TextBox>(clicked), SlideshowIntervalBox)))
        {
            CommitSlideshowInterval();
            FocusBoard();
        }

        if (_renameBox is null) return;
        if (e.OriginalSource is DependencyObject source && ReferenceEquals(FindAncestor<TextBox>(source), _renameBox)) return;
        CommitPendingRename();
    }

    private void CommitPendingRename()
    {
        if (_renameBox is { DataContext: BoardTab { IsRenaming: true } tab } box) CommitRename(tab, box.Text);
    }

    /// <summary>
    /// Confirma el nombre. Vacío (o solo espacios) REVIERTE al que tenía: una pestaña sin nombre
    /// no se puede distinguir en la tira, y confirmar un vacío casi siempre es un accidente.
    /// Renombrar es un cambio sin guardar como cualquier otro: el nombre vive en el archivo.
    /// </summary>
    private void CommitRename(BoardTab tab, string text)
    {
        _renameBox = null;
        tab.IsRenaming = false;
        var name = text.Trim();
        if (name.Length > 0) tab.Name = name;
        FocusBoard();
        RefreshModified();
    }

    /// <summary>
    /// Devuelve el foco a la ventana. Sin esto el foco queda en la caja ya oculta y el próximo
    /// Espacio o A/B no llega a los atajos (que se saltean mientras se escribe en una caja).
    /// </summary>
    private void FocusBoard() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Focus());

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null and not T)
            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        return node as T;
    }

    #endregion

    /// <summary>
    /// Segunda pasada del cierre: los reproductores ya se detuvieron (o se venció la espera) y
    /// la ventana se puede cerrar de verdad. Ver <see cref="BeginFastClose"/>.
    /// </summary>
    private bool _playersReleased;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_playersReleased) return;

        // UNA sola pregunta, por el archivo entero. Cancelar aborta el cierre.
        if (!ConfirmDiscardChanges())
        {
            e.Cancel = true;
            return;
        }

        // No se escribe NINGÚN estado al cerrar. El único lugar donde viven los boards es su
        // archivo .mboard, y ahí se escribe cuando el usuario lo pide.
        //
        // El cierre de verdad se POSTERGA una vuelta: WPF no deja esconder una ventana desde
        // adentro de su propio Closing (tira InvalidOperationException), y esconderla es
        // justamente lo primero que hay que hacer. Ver BeginFastClose.
        e.Cancel = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Send, BeginFastClose);
    }

    /// <summary>
    /// Cierre rápido: la ventana desaparece YA y los reproductores se detienen en paralelo por
    /// detrás.
    ///
    /// Bug reportado: con varios videos el cierre tardaba segundos y se veía cerrar "video por
    /// video". Cada <c>MediaPlayer.Stop()</c> de libvlc bloquea ~100-500ms y se hacían en fila en
    /// el hilo de UI, con la ventana visible y congelada. Ahora el Stop corre en otros hilos
    /// (VlcEngine.Release) y el que mira solo ve la ventana irse.
    ///
    /// Con pestañas es el MISMO camino, estirado: se sueltan los boards de TODAS, y todos sus
    /// players se detienen en paralelo — el cierre sigue costando lo del Stop más lento, no la
    /// suma de todas las pestañas.
    ///
    /// ⚠ Se ESCONDE y no se cierra hasta que terminaron los Stop. No es cosmético: cerrar
    /// destruye los HWND de los VideoView, y un vout de VLC que todavía no se detuvo quedaría
    /// dibujando sobre una ventana hija de una ventana muerta. Escondida, la ventana nativa
    /// sigue viva hasta que el último player soltó su salida. Mismo invariante que
    /// "desenganchar antes de liberar", estirado a todo el cierre.
    ///
    /// La espera tiene techo (<see cref="VlcEngine.ReleaseTimeout"/>): un VLC trabado no puede
    /// dejar un proceso invisible vivo para siempre.
    /// </summary>
    private async void BeginFastClose()
    {
        try
        {
            // Los exploradores de ComfyUI (ventanas propias, con dueño) se van con la ventana: esconder
            // al dueño NO esconde a las ventanas que posee, y quedarían flotando sobre un board cerrado.
            foreach (var owned in OwnedWindows.Cast<Window>().ToList()) owned.Close();
            Hide();
            _modifiedRefresh.Stop();
            foreach (var tab in _tabs) tab.Board.Dispose();
            // El panel por el MISMO camino: sus players se detienen en paralelo con los demás.
            _dock.Dispose();
            await Task.WhenAny(VlcEngine.WhenReleased(), Task.Delay(VlcEngine.ReleaseTimeout));
        }
        finally
        {
            // En el finally: pase lo que pase, la app se termina cerrando. Una excepción acá
            // dejaría un proceso escondido que el usuario ni ve para matarlo.
            _playersReleased = true;
            Close();
        }
    }

    #region Archivos de board

    /// <summary>Ctrl+N: archivo nuevo con una sola pestaña vacía (con el aviso del archivo actual).</summary>
    private void NewDocument()
    {
        if (!ConfirmDiscardChanges()) return;
        LoadBlankDocument();
    }

    private void OpenWithDialog()
    {
        // "Abrir" REEMPLAZA el documento entero (todas sus pestañas): primero el aviso.
        if (!ConfirmDiscardChanges()) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Abrir board",
            Filter = BoardFile.DialogFilter,
            DefaultExt = BoardFile.Extension,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true) OpenPath(dialog.FileName);
    }

    /// <summary>
    /// Abre un archivo en ESTA ventana, reemplazando todas las pestañas. El aviso de cambios sin
    /// guardar lo hace quien llama (al arrancar no hay nada que perder).
    /// </summary>
    private void OpenPath(string path)
    {
        // Se lee ANTES de tocar las pestañas: si el archivo está corrupto, el documento actual
        // queda intacto en vez de reemplazado por nada.
        var full = Path.GetFullPath(path);
        if (BoardStore.LoadFrom(full) is not { } document)
        {
            MessageBox.Show(
                $"No se pudo leer el board:\n\n{path}\n\nEl archivo puede estar corrupto o no ser un .mboard válido.",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ReplaceDocument(document.Tabs, document.ActiveTab, document.Dock);
        // ANTES de MarkSaved: si el archivo no se pudiera releer, la foto sale de serializar la
        // memoria, y tiene que incluir el intervalo que trajo el archivo.
        SetSlideshowSeconds(document.SlideshowSeconds);
        Media.Comfy.ComfyFieldPicks.Set(document.ComfyFields);
        MarkSaved(full);
    }

    /// <summary>
    /// Guarda TODAS las pestañas en el archivo; si todavía no hay ninguno, se comporta como
    /// "Guardar como". Devuelve true si quedó guardado — el aviso de cierre depende de ese dato
    /// para saber si puede dejar cerrar.
    /// </summary>
    private bool Save() => _filePath is null ? SaveAs() : Write(_filePath);

    /// <summary>Devuelve false si el usuario canceló el diálogo o si el guardado falló.</summary>
    private bool SaveAs()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Guardar board",
            Filter = BoardFile.DialogFilter,
            DefaultExt = BoardFile.Extension,
            AddExtension = true,
            FileName = _filePath is not null
                ? Path.GetFileName(_filePath)
                : "board" + BoardFile.Extension,
        };

        if (dialog.ShowDialog() != true) return false;

        return Write(BoardFile.EnsureExtension(dialog.FileName));
    }

    private bool Write(string path)
    {
        var error = BoardStore.SaveTo(path, CurrentTabs(), _tabs.IndexOf(_active!), CurrentDock(), _slideshowSeconds,
            Media.Comfy.ComfyFieldPicks.Current);
        if (error is not null)
        {
            // Un "guardar" que falla en silencio es la peor mentira que le podés decir al usuario:
            // se va tranquilo creyendo que su trabajo está a salvo.
            MessageBox.Show($"No se pudo guardar el board:\n\n{error}",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        MarkSaved(path);
        return true;
    }

    private void Associate()
    {
        if (BoardFile.Register())
        {
            AssociateButton.Visibility = Visibility.Collapsed;
            MessageBox.Show(
                $"Listo. Los archivos {BoardFile.Extension} ahora abren con esta app al doble click.",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(
                "No se pudo registrar la extensión. Puede estar bloqueado por una política del sistema.",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Carga en el sector seleccionado el archivo que haya en el portapapeles.
    ///
    /// Acepta las DOS formas en que un path llega al portapapeles, porque el usuario no piensa
    /// en cuál es: copiar el archivo en el Explorer (Ctrl+C, que deja una LISTA DE ARCHIVOS) o
    /// copiar la ruta como texto ("Copiar como ruta de acceso" de Windows, o pegada de cualquier
    /// lado). Soportar solo una de las dos haría que la feature funcione día por medio.
    /// </summary>
    private void PasteMediaPath()
    {
        if (SelectedSector is not { } sector) return;

        string? path = null;
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                path = Clipboard.GetFileDropList().Cast<string?>().FirstOrDefault(
                    p => p is not null && MediaKinds.IsSupported(p));
            }
            else if (Clipboard.ContainsText())
            {
                // "Copiar como ruta de acceso" de Windows envuelve el path en comillas.
                var texto = Clipboard.GetText().Trim().Trim('"');
                if (MediaKinds.IsSupported(texto)) path = texto;
            }
        }
        catch
        {
            // El portapapeles es un recurso compartido de todo el sistema: otra app puede
            // tenerlo tomado justo en este instante. Que falle no puede voltear la app.
            return;
        }

        if (path is null)
        {
            MessageBox.Show(
                "En el portapapeles no hay ningún archivo de media soportado.\n\n"
                + "Copiá el archivo desde el Explorer, o copiá su ruta como texto.",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!File.Exists(path))
        {
            MessageBox.Show($"El archivo no existe:\n\n{path}",
                "Ampz MediaBoard", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        sector.Adopt(path);
    }

    /// <summary>
    /// El título es el del ARCHIVO (no el de la pestaña activa: el archivo es el documento, y
    /// cambiar de pestaña no cambia en qué archivo estás) y dice SIEMPRE sobre cuál trabajás — o
    /// que todavía no hay ninguno. Con cambios sin guardar lleva "•" pegado al nombre.
    ///
    /// ⚠ El nombre del board va PRIMERO y la app se abrevia a "AMB". No es capricho estético:
    /// el botón de la barra de tareas de Windows trunca por la DERECHA y da lugar a unos pocos
    /// caracteres. Con "Ampz MediaBoard — " adelante (18 caracteres antes de empezar a decir
    /// algo), el nombre del board se cortaba SIEMPRE y todas las ventanas se veían idénticas
    /// — que es justo cuando más lo necesitás, con varios boards abiertos a la vez (la app es
    /// multi-instancia a propósito). Lo que identifica va primero; la marca, al final, donde
    /// puede perderse sin costo.
    /// </summary>
    private void UpdateTitle()
    {
        var name = _filePath is null ? "Board sin guardar" : Path.GetFileNameWithoutExtension(_filePath);
        var title = $"{name}{(_isModified ? " •" : "")} — AMB";
        if (Title != title) Title = title;
    }

    #endregion

    /// <summary>
    /// Pinta la versión en la barra, LEÍDA DEL ASSEMBLY en runtime.
    ///
    /// El número no se escribe acá ni en el XAML a propósito: la única fuente de verdad es
    /// <c>&lt;Version&gt;</c> en el .csproj, de donde el SDK deriva la versión del assembly.
    /// Tipearlo en la UI crearía un segundo número que tarde o temprano deja de coincidir con el
    /// binario — y una versión que miente es peor que no mostrar ninguna.
    /// </summary>
    private void ShowVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var texto = version is null ? string.Empty : $"v{version.Major}.{version.Minor}.{version.Build}";

        // ⚠ El sufijo "dev" NO es decoración: con la cadencia de release actual el trabajo en
        // develop NO mueve la versión, así que el build de Debug y el Release publicado muestran
        // el MISMO número. Sin esta marca es imposible saber a ojo cuál de los dos estás usando
        // — y eso ya costó una sesión entera de debug persiguiendo una feature que sí existía,
        // pero en el otro binario.
#if DEBUG
        texto += "  dev";
#endif

        VersionLabel.Text = texto;
    }

    /// <summary>
    /// Contenido del Popup de ayuda ("?" / F1). Vive acá, al lado de OnPreviewKeyDown, para que
    /// agregar un atajo y documentarlo sea el mismo cambio. Espejo de la tabla de CLAUDE.md.
    /// </summary>
    private static readonly KeyValuePair<string, string>[] ShortcutHelp =
    [
        new("Espacio", "Pausar / reanudar TODOS los clips (pestaña + panel; no corta “correr una vez”)"),
        new("A / B", "Marker de inicio / fin en el playhead"),
        new("L", "Prender / apagar loop"),
        new("P", "Loop ida y vuelta"),
        new("F", "Expandir / restaurar el sector (Esc restaura)"),
        new("Rueda", "Zoom alrededor del cursor: sobre la imagen (arrastrar: mover) o sobre el track (Shift: correr)"),
        new("0", "Zoom del sector a 1× (o click en el chip “N×”)"),
        new("- / +", "Velocidad de TODOS los clips: más lenta / más rápida (0,25× … 2×)"),
        new("1", "Velocidad a 1× (o click en el valor de la barra)"),
        new("Shift+click mute", "Solo"),
        new("Doble click", "Copiar el path del archivo"),
        new("Ctrl+V", "Cargar el archivo del portapapeles"),
        new("Ctrl+R", "Correr todo una vez (A→B, todos juntos)"),
        new("Ctrl+E", "Distribuir"),
        new("Ctrl+P", "Slideshow: recorrer las pestañas (Esc o cambiar de pestaña lo detiene)"),
        new("Ctrl+T / Ctrl+W", "Agregar / quitar pestaña"),
        new("Ctrl+Tab", "Pestaña siguiente (Shift: anterior)"),
        new("Ctrl+1…9", "Ir a la pestaña N (9 = última)"),
        new("Ctrl+Shift+RePág", "Mover pestaña (también AvPág)"),
        new("Doble click pestaña", "Renombrar"),
        new("Ctrl+N / Ctrl+O", "Nuevo / Abrir"),
        new("Ctrl+S", "Guardar (Shift: Guardar como)"),
        new("F11 / Esc", "Pantalla completa / salir"),
        new("F1", "Esta ayuda"),
    ];

    #region Pantalla completa

    /// <summary>
    /// Cómo estaba la ventana antes de irse a pantalla completa. Se guarda el trío entero porque
    /// volver "a lo que había" es parte del contrato de F11: si al salir te dejara la ventana
    /// maximizada cuando la tenías a medio monitor, el atajo dejaría de ser un toggle y pasaría a
    /// ser un cambio de layout permanente.
    /// </summary>
    private WindowStyle _styleAntesDePantallaCompleta;
    private WindowState _stateAntesDePantallaCompleta;
    private ResizeMode _resizeAntesDePantallaCompleta;

    private bool _pantallaCompleta;

    private void TogglePantallaCompleta()
    {
        if (_pantallaCompleta) SalirDePantallaCompleta();
        else EntrarEnPantallaCompleta();
    }

    private void EntrarEnPantallaCompleta()
    {
        if (_pantallaCompleta) return;

        _styleAntesDePantallaCompleta = WindowStyle;
        _stateAntesDePantallaCompleta = WindowState;
        _resizeAntesDePantallaCompleta = ResizeMode;

        // ⚠ El paso por Normal ANTES de Maximized NO es redundante. Si la ventana YA estaba
        // maximizada, cambiarle el WindowStyle no la re-maximiza: Windows le deja el rectángulo
        // que ya tenía, que es el ÁREA DE TRABAJO — o sea, con la barra de tareas encima del
        // board. Se ve como "casi pantalla completa" y es de esos bugs que uno atribuye al
        // monitor. Re-maximizar desde Normal recalcula el rect contra la pantalla COMPLETA.
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;

        // La tira de pestañas se va con la barra: pantalla completa es el BOARD, nada más.
        TopBar.Visibility = Visibility.Collapsed;
        TabStrip.Visibility = Visibility.Collapsed;
        _pantallaCompleta = true;
        ReplayPhotoEffectsAfterLayout();
    }

    private void SalirDePantallaCompleta()
    {
        if (!_pantallaCompleta) return;

        // El orden inverso al de entrada, por el mismo motivo: se restaura el estilo con la
        // ventana en Normal y recién después el estado que tenía.
        WindowState = WindowState.Normal;
        WindowStyle = _styleAntesDePantallaCompleta;
        ResizeMode = _resizeAntesDePantallaCompleta;
        WindowState = _stateAntesDePantallaCompleta;

        TopBar.Visibility = Visibility.Visible;
        TabStrip.Visibility = Visibility.Visible;
        _pantallaCompleta = false;
        ReplayPhotoEffectsAfterLayout();
    }

    /// <summary>
    /// Al entrar/salir de pantalla completa la foto no cambia de visibilidad (solo de tamaño), así
    /// que su efecto no se re-dispara solo: se pide acá, para pestaña activa y panel fijado. Con
    /// prioridad Loaded: recién después del re-layout al tamaño nuevo, para que el efecto arranque
    /// sobre el cuadro que el usuario va a ver. La animación vive en SectorView (capa de render).
    /// </summary>
    private void ReplayPhotoEffectsAfterLayout() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Controls.SectorView.ReplayPhotoEffects(this));

    #endregion

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Arrastrando una pestaña: Esc cancela (vuelve al orden original) y NINGÚN otro atajo
        // corre. Un Ctrl+W o un Ctrl+O a mitad del arrastre cambiaría la colección que se está
        // reordenando por debajo del mouse.
        if (_tabDrag is { Active: true })
        {
            if (e.Key == Key.Escape) EndTabDrag(commit: false);
            e.Handled = true;
            return;
        }

        // Escribiendo el nombre de una pestaña, las teclas son TEXTO: sin esto, tipear una "A"
        // movería el marker de loop y el Espacio daría play en vez de escribir un espacio.
        if (Keyboard.FocusedElement is TextBox) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            switch (e.Key)
            {
                case Key.S when shift:
                    SaveAs();
                    e.Handled = true;
                    return;
                case Key.S:
                    Save();
                    e.Handled = true;
                    return;
                case Key.O:
                    OpenWithDialog();
                    e.Handled = true;
                    return;

                // Nuevo = ARCHIVO nuevo (con el aviso del actual); Ctrl+T = una pestaña más EN
                // el archivo. Antes eran el mismo gesto, cuando cada pestaña era su propio archivo.
                case Key.N:
                    NewDocument();
                    e.Handled = true;
                    return;
                case Key.T:
                    AddTabToDocument();
                    e.Handled = true;
                    return;
                case Key.W:
                    CloseTab(_active!);
                    e.Handled = true;
                    return;
                case Key.Tab:
                    CycleTab(shift ? -1 : 1);
                    e.Handled = true;
                    return;
                // Mover la pestaña activa, como en los navegadores y VS Code. Además del
                // arrastre: es el camino exacto (y el que usan las pruebas).
                case Key.PageUp when shift:
                    MoveActiveTab(-1);
                    e.Handled = true;
                    return;
                case Key.PageDown when shift:
                    MoveActiveTab(1);
                    e.Handled = true;
                    return;
                case >= Key.D1 and <= Key.D9:
                    JumpToTab(e.Key - Key.D0);
                    e.Handled = true;
                    return;
                case >= Key.NumPad1 and <= Key.NumPad9:
                    JumpToTab(e.Key - Key.NumPad0);
                    e.Handled = true;
                    return;

                case Key.V:
                    PasteMediaPath();
                    e.Handled = true;
                    return;

                // Reparte el espacio en partes iguales. NO pasa por el guard de "hay un sector
                // seleccionado" que está más abajo: es una acción sobre el board ENTERO, y un
                // board recién abierto puede no tener ninguna celda activa.
                case Key.E:
                    Board.Distribute();
                    e.Handled = true;
                    return;

                // Correr todo una vez: también es de TODO lo visible (pestaña + panel), no del
                // sector seleccionado — por eso va antes del guard, como Distribuir.
                case Key.R:
                    RunAllOnce();
                    e.Handled = true;
                    return;

                // Slideshow: recorre las pestañas. También del documento entero, antes del guard.
                case Key.P:
                    ToggleSlideshow();
                    e.Handled = true;
                    return;
            }
        }

        // ⚠ F11 y Esc van ANTES del guard de "hay un sector seleccionado". La pantalla completa no
        // tiene NADA que ver con qué sector está seleccionado, y un board recién abierto puede no
        // tener ninguno: colgarla del guard haría que el atajo funcione día por medio.
        switch (e.Key)
        {
            // Esc sale PRIMERO de la expansión (la pestaña activa y/o el panel); recién el Esc
            // siguiente sale de pantalla completa. Va antes que el de pantalla completa por eso.
            case Key.Escape when Board.Expanded is not null || _dock.Board.Expanded is not null:
                Board.CollapseExpand();
                _dock.Board.CollapseExpand();
                e.Handled = true;
                return;

            // Después de la expansión y ANTES que pantalla completa: el uso típico es F11 + Ctrl+P
            // (mirar las pestañas pasar a pantalla completa). El primer Esc corta el slideshow y te
            // deja mirando la pestaña donde estabas, todavía en pantalla completa; el siguiente
            // sale. Un Esc que hiciera las dos cosas te sacaría de golpe de lo que estabas mirando.
            case Key.Escape when _slideshowRunning:
                StopSlideshow();
                e.Handled = true;
                return;

            case Key.F11:
                TogglePantallaCompleta();
                e.Handled = true;
                return;

            // F1 = ayuda de atajos. En pantalla completa la barra (y el "?" donde se ancla el
            // Popup) está escondida: ahí no se abre, para no dejar un Popup flotando sin ancla.
            case Key.F1 when !_pantallaCompleta:
                HelpPopup.IsOpen = !HelpPopup.IsOpen;
                e.Handled = true;
                return;

            // Esc SALE de pantalla completa, pero solo si estás en pantalla completa. Es la
            // convención universal (y sin bordes ni barra, la salida a mano no es evidente).
            // Marcarlo como Handled fuera de ese caso sería robarle el Esc a cualquier otra cosa.
            case Key.Escape when _pantallaCompleta:
                SalirDePantallaCompleta();
                e.Handled = true;
                return;

            // Espacio = pausar / reanudar TODO lo visible (pestaña activa + panel), no el sector
            // seleccionado (decisión del usuario; el ▶ de cada sector sigue siendo por sector). Va
            // antes del guard: tiene que andar sin nada seleccionado. NO cancela "correr todo una
            // vez": ver Board/PlayAll y SectorNode.PauseForAll.
            case Key.Space:
                PlayAll.Toggle(RunOnce.Scope(Board, _dock.Board));
                e.Handled = true;
                return;

            // Velocidad global: - / + un paso (fila de arriba y teclado numérico), 1 = volver a 1×.
            // ⚠ - y + y no [ ]: en el teclado latinoamericano/español los corchetes van con AltGr
            // (y la tecla "física" de [ es otra), mientras que - y + son teclas propias en todos.
            // Sin modificadores: Ctrl+1 es "ir a la pestaña 1" y Shift++ es otra tecla.
            case Key.OemMinus or Key.Subtract when Keyboard.Modifiers == ModifierKeys.None:
                SetSpeed(PlaybackSpeed.Slower(SectorNode.GlobalRate));
                e.Handled = true;
                return;
            case Key.OemPlus or Key.Add when Keyboard.Modifiers == ModifierKeys.None:
                SetSpeed(PlaybackSpeed.Faster(SectorNode.GlobalRate));
                e.Handled = true;
                return;
            case Key.D1 or Key.NumPad1 when Keyboard.Modifiers == ModifierKeys.None:
                SetSpeed(PlaybackSpeed.Normal);
                e.Handled = true;
                return;
        }

        if (SelectedSector is not { } sector) return;

        switch (e.Key)
        {
            // A y B fijan los markers DONDE ESTÁ EL PLAYHEAD. Es el flujo real de marcar una
            // zona: mirás el clip, y en el momento exacto apretás la tecla. Buscar el frame
            // arrastrando el marker a ojo es mucho más lento y mucho menos preciso.
            case Key.A when sector.DurationMs > 0:
                sector.LoopStartMs = Math.Min(sector.PositionMs, sector.LoopEndMs - 120);
                e.Handled = true;
                break;

            case Key.B when sector.DurationMs > 0:
                sector.LoopEndMs = Math.Max(sector.PositionMs, sector.LoopStartMs + 120);
                e.Handled = true;
                break;

            // F = expandir / restaurar el sector seleccionado, en el board donde vive (pestaña o
            // panel: cada uno expande dentro de su propia vista).
            case Key.F:
                (ReferenceEquals(_dock.Board.Selected, sector) ? _dock.Board : Board).ToggleExpand(sector);
                e.Handled = true;
                break;

            case Key.L:
                sector.LoopEnabled = !sector.LoopEnabled;
                e.Handled = true;
                break;

            // 0 = los zooms del sector (track e imagen) vuelven a 1×. Runtime puro: no es un cambio
            // sin guardar. Fila de números y teclado numérico, sin Ctrl (Ctrl+1…9 son pestañas).
            case Key.D0 or Key.NumPad0:
                sector.ResetZoom();
                e.Handled = true;
                break;

            // P = el ⇄ del sector: loop ida y vuelta. Mismo camino que el botón
            // (SectorNode.TogglePingPong), así que rechaza igual (zona > 30 s, sin ffmpeg).
            // Solo video: en un audio el ida y vuelta lo dejaría mudo (MediaKinds.SupportsPingPong).
            case Key.P when AmpzMediaBoard.Media.MediaKinds.SupportsPingPong(sector.Kind):
                sector.TogglePingPong();
                e.Handled = true;
                break;
        }
    }
}
