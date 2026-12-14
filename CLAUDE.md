# Ampz MediaBoard

Board de media para Windows: la pantalla se **parte en sectores** (tipo tmux/OBS) y a cada uno se
le arrastra un video, audio o imagen. Cada video tiene play/pausa y una **zona de loop** con markers A/B.
Uso previsto: estudio/referencia, **2 a 8 sectores** (no VJ de 20 celdas: un MediaPlayer por sector
y seek preciso se pagan en CPU). App hermana de `ampz desktop booster`, **sin código compartido**.

Regla de lectura: lo que aparece acá como ⚠ ya costó un bug. No lo "simplifiques" sin leer el porqué.

---

## Producto versionado

```
version_source:     AmpzMediaBoard.csproj → <Version>
production_branch:  main
```

- `<Version>` es la ÚNICA verdad; la UI la lee del assembly (`MainWindow.ShowVersion`). Un número
  tipeado en otro lado es drift: cablealo a la fuente.
- Bump por conventional commits acumulados (`!`/`BREAKING CHANGE` → major, `feat:` → minor, resto →
  patch), en commit `chore(release): vX.Y.Z` sobre `develop` ANTES del merge a `main`.
- ⚠ **Cadencia**: cada cambio → commit + `git push origin develop`, **sin tocar versión**. `main`,
  bump y tag **SOLO** con pedido explícito ("cerrá release", "sacá versión", "promocioná a main").
  Al cerrar: `git push origin main develop --follow-tags`. (Ya se cortaron cinco releases en una
  tarde por confundir commitear con releasear.)
- Push automático, no preguntar. Remoto: `git@github.com:Feriksson/ampz-mediaboard.git`.

---

## Stack & build

- **.NET 10** `net10.0-windows`, WPF. **x64 únicamente** (libvlc nativa solo `win-x64`; otro target →
  `DllNotFoundException` en `Core.Initialize()`). `app.manifest` PerMonitorV2.
- ⚠ Los ImplicitUsings de WPF no traen `System.IO`: el `.csproj` declara `<Using Include="System.IO" />`.
- ⚠ `tools/` está fuera del globbing (`<Compile Remove="tools\**" />`); sin eso los `Program.cs` de
  las sondas rompen el build ("más de un punto de entrada").
- Paquetes: `LibVLCSharp.WPF` 3.10.0, `VideoLAN.LibVLC.Windows` 3.0.23.1, `CommunityToolkit.Mvvm` 8.4.2.

### Ciclo build OBLIGATORIO (lo hace el agente)

Tras cada recompilada, dejar la app corriendo con el binario nuevo. El `.exe` abierto bloquea el
build (`MSB3027`/`MSB3021` = app abierta, no error de código):

1. `powershell.exe -Command "Stop-Process -Name AmpzMediaBoard -Force -ErrorAction SilentlyContinue"`
2. `dotnet build "AmpzMediaBoard.csproj"`
3. `powershell.exe -Command "Start-Process 'bin\Debug\net10.0-windows\AmpzMediaBoard.exe'"`
4. `powershell.exe -Command "Get-Process -Name AmpzMediaBoard -ErrorAction SilentlyContinue | Select-Object Id,MainWindowTitle"`

Nunca metas `$_` en esos strings (bash lo expande).

### Release / publish

```powershell
dotnet publish AmpzMediaBoard.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true
```

- Autocontenido (~411 MB, +134 MB de ffmpeg). Correr **`tools/fetch-ffmpeg.ps1` antes**: el
  `.csproj` copia `third_party/ffmpeg/` solo si existe; si no, el ⇄ sale deshabilitado.
- ⚠ **NO** `PublishTrimmed` (XAML y callbacks nativos por reflexión → fallas en runtime en la
  máquina del usuario). **NO** `PublishSingleFile` (`Core.Initialize()` no encuentra
  `libvlc\win-x64\`).
- Podar plugins de VLC achica, pero cada plugin borrado es un formato que deja de abrir en silencio.
- ⚠ **Si existe `publish/` y la asociación `.mboard` apunta ahí, REPUBLICÁ tras cada cambio**: el
  doble click abre el Release, no Debug. Debug muestra **`dev`** junto a la versión (`#if DEBUG` en
  `ShowVersion`): no saques esa marca.

### Ícono

`ampz-mediaboard.ico` se genera desde `video-marketing.png` con `tools/make-ico.ps1` (multi-res
real; un PNG renombrado no sirve). Hacen falta `<ApplicationIcon>` (exe) **y** `<Resource>` +
`Icon=` en la Window (ventana).

---

## Por qué LibVLCSharp (no lo revoques sin datos nuevos)

- `MediaElement`: loop por polling, sin control. **FFME**: abandonado (última estable 2021, net5,
  clavado a FFmpeg 4.4). **LibVLCSharp 3.10**: target net10 explícito, mantenido, codecs propios.
- Render actual: `VideoView` (HWND hosteado) por velocidad de prototipo, **deuda asumida**
  (airspace, parpadeo, eventos tragados). Migración prevista a custom rendering
  (`SetVideoCallbacks` → `WriteableBitmap`), contenida a `Controls/SectorView.xaml.cs`. Esa
  migración elimina los seis bugs de HWND, el congelado de splitter y los re-montajes.

---

## Arquitectura

### Layout = árbol binario (`Layout/LayoutNode.cs`)

`SplitNode` (Orientation, Ratio 0..1, First, Second — siempre 2 hijos) y `SectorNode` (hoja: media +
loop; es a la vez nodo y ViewModel, a propósito). `Ratio` es proporción, nunca píxeles. Cerrar un
sector sube a su hermano; cerrar el ÚLTIMO lo vacía (un board sin sectores no tiene salida).

**Distribuir** (`BoardViewModel.Distribute`, `Ctrl+E`): `ratio = hojas(First)/hojas(total)`, no 0.5
(0.5 iguala hermanos, no sectores). ⚠ Dispara `RatiosChanged` (→ `BoardView.ApplyRatios` reescribe
las `GridLength`), **no** `LayoutChanged`: este reconstruye todo y re-monta cada clip.

### ⚠ Arrastrar un divisor CONGELA los sectores

Cada video es una ventana nativa; re-layout por píxel con VLC decodificando = slideshow. Dos mitades:
`SectorNode.Freeze/Thaw` (pausa, `Tick()` los saltea) + `SectorView.SetFrozen` (VideoView
**`Collapsed`**, no `Hidden`: Hidden sigue en el layout). Orquesta `BoardView` desde el
`DragStarted`/`DragCompleted` del splitter.
- Descongelar cuelga de `DragCompleted`, que también dispara con `Esc`.
- Solo se reanuda lo que estaba reproduciendo (`_resumeAfterThaw`).
- En `SyncRender` el congelado va en la MISMA expresión de `Video.Visibility` (evita carrera).
- Velo "Redimensionando…" en vez de negro.

### Un solo latido

UN `DispatcherTimer` ~33 ms por board activo itera todos los sectores. Ocho timers = jitter en el
corte del loop. Boards en segundo plano: timer **detenido**.

### ⚠ VLC se precalienta (`VlcEngine.Warmup`)

`new LibVLC()` escanea ~323 DLL de plugins (sin `plugins.dat`): 250 ms caliente, hasta **17 s en
frío**. `App.OnStartup` lo dispara tras `Show()` en un hilo **propio** `BelowNormal` (no del pool).
`_shuttingDown` va dentro del lock de `Shutdown()`. Descartado precargar DLL de plugins a mano (rutas
hardcodeadas que se rompen al podar). Regresión: `tools/test-warmup.ps1` (mide el hecho, no tiempo).

### Zona de loop (`SectorNode.EnforceLoop`)

Al conocerse la duración, la zona cubre el clip entero. TRES disparadores de salto a A:
1. el clip terminó (`Ended`) — ⚠ `player.Time` da **-1** al terminar; no colapsarlo a 0. Desde
   `Ended` no hay seek: `Stop()` + `Play()`;
2. el playhead llega a B;
3. el playhead quedó antes de A (arrastrar A hacia adelante).

La zona se sanea en cada vuelta. Constantes no arbitrarias: `LoopGuardMs = 40` (polling de 33 ms),
`ReseekCooldownMs = 150` (evita ráfagas), `RelaunchCooldownMs = 500`, `TailGuardMs = 150`,
`MaxExtrapolationMs = 600`. `LibVLC` con `--no-input-fast-seek`. El seek de VLC **no es
frame-exact**: el hipito de decenas de ms es límite del motor, no bug (loop sin costura = v2,
pre-decodificar a RAM).

**⚠ Intervalo negro entre repeticiones** (no es config de VLC): `SeekTo` (input abierto, hipito) vs
`RestartFrom` (reabre el archivo: cientos de ms en negro). Con B = final, siempre caía en
`RestartFrom`. Arreglo en dos mitades:
- `TailGuardMs`: la zona efectiva cierra 150 ms antes del final real (es un `Min`).
- **`player.Time` avanza a SALTOS** (~324 ms): `Tick()` extrapola con reloj de pared
  (`_lastRealTimeMs`), solo mientras reproduce, con techo `MaxExtrapolationMs`, y `Reanchor()` tras
  `SeekTo`/`RestartFrom`.
- `RestartFrom` queda como red. Regresión: `tools/test-restart.ps1` caso 3 — discrimina por el
  ESTADO de VLC (`Ended`/`Stopped`) leído antes de `Tick()`, no por la posición.

### Loop ida y vuelta / ping-pong (⇄ o `P`)

libvlc no reproduce al revés → **ffmpeg pre-genera UN archivo** (ida + vuelta + colchón) y el sector
loopea ese archivo. Sin audio, zona ≤ 30 s, salida ≤ 720p.

| Pieza | Dónde |
|---|---|
| Reglas puras (zona, tope, mapeo, clave, args) | `Media/PingPongMath.cs` |
| Proceso ffmpeg + caché (uno a la vez, cancelable matando, `.partial` + rename) | `Media/PingPongRenderer.cs` |
| Orquestación (debounce 600 ms, rechazo, cambio de fuente) | `SectorNode`, región "Ping-pong" |
| UI (⇄ + estado junto al reloj) | `SectorView.SyncPingPong` |

```
ffmpeg -ss A -t d -i <src> -an -sn -dn -filter_complex
  "[0:v]scale=-2:'min(720,ih)',format=yuvj420p,split=3[f][r][p];[r]reverse[rv];
   [p]trim=duration=PAD,setpts=PTS-STARTPTS[pp];[f][rv][pp]concat=n=3:v=1:a=0[out]"
  -map [out] -c:v mjpeg -q:v 3 <out>.mkv
```

- ffmpeg: build **LGPL v3 estático fijado** (BtbN `n8.1.3-9-g29e619e767`, SHA256) vía
  `tools/fetch-ffmpeg.ps1` → `third_party/ffmpeg/` (gitignored, con LICENSE y NOTICE). **Nunca se
  commitea ni se usa el del PATH.** Sin él la feature se deshabilita sola.
- MJPEG intra-only (LGPL no trae x264; todo cuadro es keyframe → seek exacto). `-ss/-t` de
  **entrada** (seek exacto; `-t`, no `-to`). Escalar **antes** del `split` (`reverse` guarda la zona
  en RAM: ~1,7 GB para 30 s → una generación a la vez y tope de 30 s).
- Forma, d = B − A: `[0,d)` ida, `[d,2d)` vuelta, `[2d,2d+pad)` colchón (pad = min(400 ms, d)) para
  que `TailGuardMs` no muerda la vuelta. El loop vuelve a 0 en 2d.
- ⚠ **`MediaPath` es SIEMPRE el original**; VLC abre `_playbackPath`. Dos relojes: `_playMs` (archivo
  que suena) y `PositionMs` (original); se traducen solo en `SetPlayPosition` con la zona **con que se
  generó** (`_ppStartMs/_ppEndMs`). `DurationMs` es siempre la del original.
- Click en timeline → punto sobre la ida, sin salir del modo. A/B fijan sobre el playhead original y
  regeneran. Ping-pong es modo del loop (prenderlo prende LOOP; apagar LOOP lo apaga).
- Zona > 30 s se **rechaza** (no se recorta), validado al prender y tras el debounce.
- Sin ffmpeg / error de ffmpeg **no apagan** `PingPong` (regla del archivo ausente: no inventar
  cambios sin guardar). Errores a `ampz-crash.log` y DiagLog.
- Cambio original ↔ generado = re-montaje seguro (`SectorNode.SwitchPlayback`: player y Media nuevos,
  `Play()` desde la vista tras `WhenReleased()`). Mientras genera, sigue sonando lo anterior y el
  estado va junto al reloj (no sobre el video: airspace).
- Audio: el generado es mudo; volumen/mute del usuario no se tocan, solo se atenúan.
- Caché descartable: `%TEMP%\AmpzMediaBoard\pingpong\<pid>\<hash>.mkv` (carpeta por proceso por la
  multi-instancia; se barren las de procesos muertos al arrancar y la propia al cerrar, después de
  `VlcEngine.Shutdown`). Clave SHA256 de (ruta en mayúsculas, mtime, A y B al ms, versión de formato).
  El `.mboard` guarda `"PingPong": true` solo si está prendido.
- Regresión: `BoardProbe` 18–21 (puro), `tools/PingPongProbe` (ffmpeg real), `tools/test-pingpong.ps1`
  (app real; detecta con `WindowFromPoint` si otra ventana tapa el board y deja ese paso sin medir).

### Expandir un sector (⤢ o `F`; `Esc` restaura)

`BoardViewModel.Expanded` (runtime, NO se persiste) + `BoardView.ApplyExpand`.
- ⚠ **Sin re-parentar el VideoView** (= re-montar): se sube por `SplitNode.PathToRoot` y en cada split
  el lado del sector va a 1*, el otro y el splitter a 0 + `Collapsed`. Restaurar = `WriteRatios` +
  Visible. ⚠ **Nunca escribir `split.Ratio`** (marcaría "•") ni pasar por `LayoutChanged`.
- Los tapados se congelan (`Freeze` + `SetFrozen`, como el arrastre); `EndInteractiveResize` y
  `SetSectorsFrozen(false)` los **saltean** (el divisor del panel descongela todo el board).
- Se suelta en Split/Close/ReplaceRoot/SwapMedia/Distribute (con Thaw) y en `Suspend` (sin Thaw: el
  Freeze de la suspensión conserva el `_resumeAfterThaw`). Funciona igual en el panel (su BoardView).
- `Esc` sale primero de la expansión (pestaña y panel), después corta el slideshow, y recién después sale de pantalla completa.
- Regresión: `BoardProbe` 22. El colapso visual y el airspace NO tienen prueba automática.

### Correr todo una vez (barra o `Ctrl+R`) — `Board/RunOnce.cs`

Cada video de la pestaña activa + panel corre A→B UNA vez, todos juntos, y queda pausado en B.
- ⚠ **Override de runtime** (`SectorNode._runOnce`): no toca `LoopEnabled`/`PingPong`/markers, no
  viaja en `MediaSnapshot`, no cambia `MatchesFile`. Usa A→B aunque el LOOP esté apagado.
- ⚠ **Dos fases, no RestartFrom en fila** (cada uno reabre el archivo: cientos de ms de desfase):
  `BeginRunOnce` pausa y busca A (RestartFrom solo si Ended/Stopped; Opening espera a Playing para
  pausar); `PollRunOnceReady` cada 15 ms; cuando todos listos o a los 1,5 s, `GoRunOnce` sobre todos
  en la misma vuelta del Dispatcher (solo `SetPause(false)` + `Reanchor`).
- Fin: `EnforceLoop` pausa en B (con `TailGuardMs`, así B = final no cae en Ended/negro); sin relanzar.
  En ping-pong corre solo la ida `[0, d)` del generado (sin re-montar).
- Cancelan (por sector): play/pausa, seek, LOOP, markers (no la zona por defecto del Tick:
  `_settingDefaultZone`), ping-pong, Unload, `SwitchPlayback`. Apretar de nuevo reinicia.
- Fuera: imágenes, vacíos, ausentes, congelados (tapados por expandir). Un clip **pendiente** arranca
  en A cuando la vista lo dispare, sin sincronía (bugs 1 y 6).
- Regresión: `BoardProbe` 23 (puro). La sincronía real con VLC NO tiene prueba automática.

### Espacio = pausar / reanudar TODO — `Board/PlayAll.cs`

Decisión del usuario: Espacio actúa sobre todo lo visible (pestaña activa + panel), con o sin sector
seleccionado; el ▶ de cada sector sigue siendo por sector. Si ALGUNO suena → pausa todos; si no →
reanuda todos. Alcance y elegibles = los de "correr todo una vez" (`RunOnce.Scope`/`Targets`).
- ⚠ **No es `TogglePlay`** (ése cancela la corrida): `SectorNode.PauseForAll`/`ResumeForAll`. En plena
  corrida, pausar y reanudar la deja en curso y sigue parando en B. **Preparando** (antes de
  `GoRunOnce`): Espacio no toca VLC, frena la LARGADA (`_runOnceHeld`): queda en curso pero quieta en
  A, y el Espacio siguiente la larga. Un sector preparando cuenta como "suena" (`IsPlayingForAll`).
- Reanudar = `SetPause(false)` + `Reanchor` sobre todos en la misma vuelta; Ended/Stopped por
  `RestartFrom` (en corrida, desde su largada). ⚠ Un clip **pendiente** no se toca (bugs 1 y 6): lo
  arranca la vista sola, y es el único que puede arrancar después de un "pausar todo".
- Regresión: `BoardProbe` 31 (regla + corrida no cancelada, sin VLC). La sincronía real NO tiene prueba automática.

### Velocidad global (barra `- 1× +`, teclas `-` / `+` / `1`) — `Media/PlaybackSpeed.cs`

UNA velocidad para toda la app (decisión del usuario), pasos fijos 0,25 / 0,5 / 0,75 / 1 / 1,25 / 1,5 /
2×. ⚠ **Runtime**: no se persiste, no viaja en `MediaSnapshot`, no es "•". Valor en
`SectorNode.GlobalRate` (estático, SIN evento: un evento estático retendría los nodos);
`MainWindow.SetSpeed` lo escribe y llama `ApplyRate()` en cada sector de TODAS las pestañas + panel.
- `MediaPlayer.SetRate`. ⚠ Un player nuevo arranca a 1×: `ApplyRate` va al crear el player (Load →
  Remount, `SwitchPlayback`), en `StartPending`, `RestartFrom`, el tick donde abre el media y `Thaw`,
  como `ApplyAudio`. Medido (libvlc 3.0.23): fijada antes del `Play` ya prende. Audio también (time-stretch).
- ⚠ **La extrapolación del `Tick` se escala por la velocidad** (`PlaybackSpeed.ExtrapolatedMs`; el techo
  `MaxExtrapolationMs` es de RELOJ, antes de escalar). Sin eso, a 0,5× el playhead estimado corre al
  doble y retrocede en cada lectura de VLC: el loop corta antes de B. `LoopGuardMs`/`TailGuardMs` se
  estiran con la velocidad > 1× (son "ticks de aire" en tiempo de clip). Cooldowns y `RunOnceSettleMs`
  siguen en reloj (a propósito).
- `[` / `]` descartados: en teclado latinoamericano/español van con AltGr. `-`/`+` sin modificadores.
- Regresión: `BoardProbe` 32 (pasos, etiqueta, extrapolación, runtime) y `tools/RestartProbe` caso 5
  (VLC real: rate=0,5 tras crear el player, avance ×0,5, el playhead estimado no retrocede).

### Slideshow (▶ en la barra o `Ctrl+P`) — `Board/Slideshow.cs` + región "Slideshow" de `MainWindow`

Recorre las pestañas en orden cada N s, dando la vuelta, con cuenta regresiva ("7s", "2:05") al lado.
- Reglas puras (siguiente con vuelta, texto, `TryParse`/clamp 2–3600, `SecondsOrNull`) en `Slideshow`.
- ⚠ **Lo para cualquier cambio MANUAL** colgándose del único camino: `SwitchTo(tab, bySlideshow)`; todo
  lo que no sea el timer pasa `false` (click, Ctrl+Tab, Ctrl+1…9, Ctrl+T/W, arrastre, Nuevo/Abrir).
  Mismo `Activate`/`Deactivate` que a mano: sin re-montajes. El panel no se entera.
- Siguiente = desde la activa del MOMENTO (`IndexOf`), no un índice guardado: reordenar/cerrar no lo rompe.
  Con arrastre activo o caja de renombrar abierta el cambio se posterga una vuelta (no se detiene).
- `Esc`: expansión → **slideshow** → pantalla completa (F11 + Ctrl+P es el uso típico: el primer Esc
  corta y te deja en la pestaña; el siguiente sale).
- Botón y no `ToggleButton` (el estado lo decide el código; "apretado" por `Tag="on"`). Timer de 200 ms
  decidido contra un deadline de `TickCount64`. Campo de intervalo: Enter/click afuera confirma (click
  afuera por `OnWindowPreviewMouseDown`, como el renombre), Esc descarta, basura vuelve al anterior.
- Intervalo = del DOCUMENTO (uno global): `"SlideshowSeconds"` en la raíz SOLO si ≠ 10, cambiarlo es
  cambio sin guardar (todo pasa por `MainWindow.SerializeDocument`). Corriendo o no: runtime, nunca "•".
- Regresión: `BoardProbe` 24. El timer y el cambio real de pestañas NO tienen prueba automática.

### Efectos de foto (✨ en la cabecera, solo imágenes) — `Media/PhotoEffect.cs` + `SectorView`

None / Ken Burns (100→112% lineal + paneo leve, ida y vuelta SIN FIN mientras se ve; un tramo dura el
intervalo si corre el slideshow, si no 10 s) / Punch-in (108→100% + fundido, 600 ms ease-out) / Fundido
(400 ms), estos dos de una pasada. Sin cross-fade entre pestañas (airspace).
- ✨ = CICLO (cada click cambia y reproduce: recorrerlo es la vista previa); "apretado" con efecto, el
  tooltip dice cuál. Reglas puras (ciclo, nombres, `ToFile`/`FromFile`, duración, fondo) en `PhotoEffects`.
- `SectorNode.PhotoEffect`: dato del clip como el ping-pong — viaja en `MediaSnapshot`, `Unload` lo
  resetea, `Relink`/`Restore` lo conservan. Persistido por NOMBRE (`"PhotoEffect": "KenBurns"`) solo si ≠
  None; desconocido → None. Cambiarlo es cambio sin guardar.
- Disparo = `Still.IsVisibleChanged` (pestaña activada, también por slideshow; imagen cargada; vuelta de
  una expansión) + cambio de efecto/`ImageSource` + **F11 entrar/salir** (`MainWindow` →
  `SectorView.ReplayPhotoEffects(this)`, recorre el árbol visual: sin evento estático que retenga vistas).
  Al esconderse se sueltan las animaciones. (Una pasada con HoldEnd dejaba la foto quieta: "no hay efecto".)
- ⚠ **Fondo desenfocado** (`BackdropHost`/`Backdrop` detrás de `Still`): con `Uniform` la foto deja
  franjas y el zoom/paneo mueve SU borde (el del elemento no entra; el de la foto sí). Solo con imagen +
  efecto (`ShowsBackdrop`); sin efecto, letterbox negro (herramienta de estudio). Misma foto en
  `UniformToFill`, blur 14, opacidad 0,55, estático. ⚠ Barato a propósito (8 sectores, F11): copia de 96 px
  de lado mayor (`BackdropScale`, `CachedBitmap` congelado, una vez por foto) + `BitmapCache` en el PADRE
  del blur (no se recalcula mientras la foto anima) + margen negativo (el blur se desvanece en el borde).
  `Backdrop.Source` se pone en código (no está bindeado).
- ⚠ Solo `BeginAnimation` sobre transform/Opacity/`RenderTransformOrigin` de la `Image` (nada bindeado
  salvo `Source`). Paneo moviendo el ORIGEN (relativo): no depende de `ActualWidth` (0 en una pestaña
  recién activada). Recorte en el `Grid StillFrame` padre (el Clip de la propia Image se transforma con
  ella). Duración del slideshow: `SectorView.SlideshowIntervalSeconds` (estático, lo pone MainWindow).
- Regresión: `BoardProbe` 25 (persistencia, snapshot, ciclo) y 26 (regla del fondo, escala). La animación
  y el fondo NO tienen prueba automática (humo a mano con capturas de la ventana).

### Nota por sector (📝 en la cabecera) — `SectorNode.Note` + `SectorView` región "Nota del sector"

Texto libre ("rs256 + gppfan") para comparar resultados lado a lado. Se ve en la **tira de
información**: una fila PROPIA del sector entre la cabecera y el video (`InfoStrip`, `Grid.Row=1`).
- ⚠ **Nunca sobre el video** (airspace): la tira achica el video lo que ocupa. Sin nota y sin editar
  se COLAPSA entera (cero píxeles): un board sin notas se ve igual que antes. El 📝 (U+1F4DD,
  verificado en "Segoe UI Symbol") aparece solo con clip (presente o ausente) y queda "apretado" con nota.
- Editar: 📝 o click en la tira. Enter / click afuera / irse a otra ventana confirma, Esc descarta
  (mismo patrón que renombrar pestañas: el `LostKeyboardFocus` solo NO alcanza, se cuelga del
  `PreviewMouseDown`/`Deactivated` de la ventana mientras edita). Al cerrar devuelve el foco a la
  ventana SOLO si seguía en la caja. Mientras la caja tiene foco, los atajos se saltean
  (`Keyboard.FocusedElement is TextBox` en `OnPreviewKeyDown`; verificado tipeando "a - 1 b+").
- Dato del CLIP, como el efecto de foto: viaja en `MediaSnapshot`, `Unload` la borra,
  `Relink`/`Remount`/`Restore` la conservan (⚠ `Remount` pasa por `Load` → `Unload`: la guarda antes).
  Siempre normalizada (`SectorNode.NormalizeNote`: una línea, sin bordes, vacío = null), la MISMA
  función al editar, escribir y normalizar lo leído. Persistida `"Note"` solo con texto y solo en
  sectores con path; editarla es cambio sin guardar. Sector vacío: sin nota (`SetNote` la ignora).
- La cabecera pasó de margen fijo a dos columnas (título `*` | botones `Auto`): agregar un botón ya
  no obliga a recalcular un margen a mano.
- Regresión: `BoardProbe` 33. La tira y la edición NO tienen prueba automática (humo a mano por UIA).

### Archivos de audio (`MediaKind.Audio`) — ♫ + nombre

mp3, wav, flac, ogg/oga, opus, m4a (ALAC incluido), aac, wma, aiff/aif, ac3, mka, ape, wv (MIDI no: VLC
lo toca solo con soundfont aparte). Mismo `MediaPlayer` que el video: transporte, zona de loop, run-once,
volumen/mute/solo/master, intercambio, fijar, archivo ausente. Los chequeos "¿lo reproduce VLC?" van por
`MediaKinds.IsPlayable` y "¿admite ⇄?" por `MediaKinds.SupportsPingPong` (solo video: el generado es
`-an`). ⇄ y `P` no existen para audio (el botón se esconde, salvo que venga prendido para poder apagarlo);
✨ sigue siendo solo imagen.
- ⚠ **Airspace / superficie**: el `VideoView` queda **Collapsed** y NO recibe el player (`SyncRender`);
  la vista es `AudioCard` (fondo oscuro + ♫ U+266B de "Segoe UI Symbol" verificado + `Title`). Para que
  VLC no abra su ventana sin HWND (bug 1) **todo** Media de audio lleva `:no-video`
  (`SectorNode.NewMediaAt`, por donde pasa todo arranque): sin pista de video no hay vout ni ventana,
  aunque el archivo traiga portada como stream. `StartWhenSurfaceReady` usa `SurfaceReady()`: para
  audio = `AudioCard` cargada, visible y no congelada (pestaña de fondo y tapados por expandir siguen
  esperando); `SetFrozen(false)` lo re-pide. Sigue esperando `WhenReleased()` como el video.
- `Remount` **saltea** el audio: no está atado a un HWND, partir/cerrar sectores no le corta el sonido.
- Límite: arrastrar un divisor también pausa el audio (mismo `Freeze` del board).
- Regresión: `BoardProbe` 27 (tipos, filtro del diálogo, predicados, run-once, ausente). Lo visual y que
  no aparezca una ventana de VLC NO tienen prueba automática.

**Onda en el track (solo audio)** — reglas puras en `Media/WaveformMath.cs`, proceso en
`Media/WaveformExtractor.cs`. `ffmpeg -v error -nostdin -i <src> -vn -sn -dn -ac 1 -ar 8000 -f s16le -`
con el ffmpeg EMPAQUETADO (`PingPongRenderer.BundledFfmpeg`, nunca PATH; sin él, timeline lisa).
- stdout se lee como STREAM binario a pedazos (nunca a string): `Accumulator` guarda un pico abs por bloque
  de 10 ms (tolera muestras partidas entre lecturas; ⚠ `Abs` por `int`, `short.MinValue` desborda) y al
  final reparte en ≤ 1500 tramos por MÁXIMO (un golpe corto no se promedia) y normaliza al pico.
- Todo fuera del hilo de UI (`Task.Run` + `ConfigureAwait(false)`), dos ffmpeg a la vez como mucho,
  cancelar = matar ffmpeg (Unload/cambio de clip). Caché en MEMORIA por (ruta en mayúsculas, mtime): swap,
  fijar y re-vincular no re-decodifican. Errores (archivo sin audio, ffmpeg caído) → `ampz-crash.log`
  `[waveform]` + DiagLog `waveform error`, timeline lisa. DiagLog `waveform <título> N picos Xms`.
- `SectorNode.Waveform` (solo lectura, se asigna en el hilo de UI) → `LoopTimeline.Peaks` **OneWay** (⚠ la
  misma regla que `PositionMs`: nunca valor local). Se dibuja un `Path` entre el riel y la zona (la zona
  es translúcida y la tiñe), una columna por píxel, `StreamGeometry` congelada rearmada SOLO si cambian
  los picos o el ancho (Relayout corre ~30 veces por segundo). Escala = clip entero, como `MsToX`.
- Regresión: `BoardProbe` 28 (puro), `tools/PingPongProbe` 6–7 (ffmpeg real: forma, caché, cancelar,
  archivo sin audio); `dotnet run --project tools/PingPongProbe -- --waveform <archivo>` imprime la onda.
  El dibujo NO tiene prueba automática.

### Zoom con la rueda — dos zooms por sector, de RUNTIME

Estado en `SectorNode` (región "Zoom con la rueda"), **no** en la vista: `BoardView.Rebuild` recrea las
vistas al partir/cerrar y el zoom se perdería por tocar OTRO sector. ⚠ **No se persiste, no viaja en
`MediaSnapshot` (intercambiar/fijar = 1×) y no es cambio sin guardar.** `Unload` resetea (clip nuevo =
1×); `Remount` conserva (como los markers). `0` (`ResetZoom`) o click en el chip "N×" vuelven a 1×.

**Track** (rueda sobre `LoopTimeline`): reglas puras en `Controls/TimelineZoom.cs` (ventana
[inicio, inicio + duración/zoom] saneada contra la duración, 1×..64× con ventana ≥ 200 ms, ancla bajo el
cursor, corrimiento, seguimiento). Estado `TrackZoom`/`TrackViewStartMs` ↔ DPs `ViewZoom`/`ViewStartMs`
**TwoWay** (como LoopStart/End; la trampa del valor local es de las OneWay).
- TODA conversión ms↔x pasa por la ventana (`LoopTimeline.View`): markers, click-seek, arrastre (el paso
  es ventana/ancho; Shift sigue siendo `min(10 ms/px, normal/4)`). Lo que cae fuera de la ventana se
  dibuja fuera del ancho (lo tapa el `ClipToBounds`), no se apila en el borde.
- **Corrimiento = Shift+rueda**, no arrastre: click en el riel ya es seek y Shift+arrastre es el fino.
- **Seguimiento tipo página** (`TimelineZoom.Follow`): solo cuando el playhead SALE de la ventana (estaba
  adentro y ya no); si el usuario la corrió lejos, no se la arranca. Corre en el callback de
  `PositionMs` (lee, nunca escribe la OneWay; escribe `ViewStartMs`).
- Onda: se rearma solo si cambian picos, ancho o ventana (no en cada tick); con mucho zoom se ve
  escalonada (1500 picos por clip: no hay más resolución).
- Chip "N×" del track: en el transporte, al lado del reloj (`SectorView.SyncZoomChips`).
- Regresión: `BoardProbe` 29 (puro + runtime). El dibujo NO tiene prueba automática.

**Imagen** (rueda sobre la foto o el video, 1×..8×; arrastre = paneo, solo con zoom): reglas puras en
`Controls/ImageZoom.cs`. Estado `ImageZoom` + centro NORMALIZADO 0..1 (`ImageCenterX/Y`), no píxeles:
sirve igual para foto y video y sobrevive a que cambie el archivo que suena (ping-pong ≤ 720p) o el
tamaño del sector (expandir, F11). Ancla y paneo se miden contra el rectángulo `Uniform` donde la imagen
se ve de verdad (`FitRect`), en DIP (con escalado de Windows, `GetPosition` NO son píxeles).
- **Foto**: `MatrixTransform` propia en `StillZoomHost`, PADRE de `Still`. ⚠ No en la Image: ella anima su
  transform/origen (Ken Burns, punch-in); así se componen. Recorte en `StillFrame`; el fondo desenfocado
  es hermano y queda quieto.
- ⚠ **Video = crop de libvlc en vivo** (`MediaPlayer.CropGeometry = "WxH+X+Y"` en píxeles del archivo,
  mismo aspecto que el original → VLC lo estira al mismo rectángulo). Un transform de WPF NO sirve
  (HWND, airspace). Verificado en la app real (libvlc 3.0.23): el recorte se ve al instante, sin reabrir;
  `player.Size(0, …)` sigue dando el tamaño del ARCHIVO con el crop puesto; null lo quita.
- ⚠ **El crop es del PLAYER**: uno nuevo arranca sin recorte. `SectorView.HookVideoCrop` lo re-aplica en el
  evento `Vout` (recién ahí se conoce el tamaño): Remount al partir/cerrar (el zoom se conserva),
  `SwitchPlayback` del ping-pong, `RestartFrom`. ⚠ El `sender` de los eventos de LibVLCSharp es su
  `MediaPlayerEventManager`, NO el MediaPlayer: el player va por clausura (con `sender as MediaPlayer` no
  se re-aplicaba nunca). El evento llega en hilo de VLC → al Dispatcher, nunca libvlc ahí. Expandir/F11
  no re-montan: el crop (en píxeles del archivo) sigue valiendo. Intercambiar/fijar = 1× (Unload).
- ⚠ **La rueda y el mouse SÍ llegan a WPF sobre el video** (medido con la app: bajo el cursor hay una
  ventana `Static` hija de la app, y los `zoom image wheel …` del DiagLog salen igual): VLC corre con
  `EnableMouseInput = false` y Windows sube WM_MOUSEWHEEL al padre, como el doble click. El paneo captura
  el mouse (`MediaArea.CaptureMouse`) recién al superar el umbral de arrastre: click y doble click
  (copiar path) siguen andando con zoom, y el arrastre para intercambiar sigue siendo de la cabecera.
- Audio (♫), vacío y ausente: sin zoom de imagen (la rueda no hace nada); el track sí.
- Chip "N×" de la imagen: en la CABECERA (no sobre el video: airspace).
- DiagLog: `zoom track …`, `zoom image wheel … ancla=…`, `zoom image … crop=WxH+X+Y src=WxH`, `… foto centro=…`.
- Regresión: `BoardProbe` 30 (puro + runtime). El crop real, el transform y la rueda sobre el HWND NO
  tienen prueba automática (humo a mano con DiagLog + PrintWindow).

### Metadata de ComfyUI — lector (`Media/Comfy/`)

Portado de ampz-mediatagger (Core + Infrastructure `Comfy`), **copiado**: sin referencia de proyecto,
sin código compartido. Sin el exportador "guardar workflow en ComfyUI".
- `ComfyMetadataReader.Read`: el formato por los PRIMEROS BYTES (⚠ nunca la extensión) → PNG
  (`tEXt`/`zTXt`/`iTXt` antes del primer `IDAT`), JPEG/WebP (textos EXIF IFD0 `workflow:{json}` y `COM`),
  MP4/MOV (`moov/udta/meta` mdta keys, `©cmt`, VideoHelperSuite), Matroska/WebM (`SimpleTag`,
  `COMMENT`, `SeekHead` tras cluster de tamaño desconocido). Solo BCL, sin ffmpeg, con SEEK: nunca lee
  los datos del media. Corrupto/cortado = sin grafo, jamás tira (`ComfyProbe` lo martilla).
- `ComfyMetadata(Workflow, Prompt)`: texto JSON. Workflow = grafo del EDITOR (widgets POSICIONALES);
  Prompt = grafo de la API (`id → class_type + inputs` con nombre).
- ⚠ **NaN / Infinity**: ComfyUI (json de Python) los escribe PELADOS; `JsonDocument` los rechaza y
  mediatagger perdía el grafo entero. `ComfyJson.Sanitize` los pasa a `null` FUERA de strings, solo si
  el parseo estricto falló. Se pierde ese valor, no el grafo.
- `ComfyMetadataCache`: lectura en el pool (`ReadAsync`), caché LRU de 64 por (ruta en mayúsculas,
  tamaño, mtime). Nunca tira: errores a `ampz-crash.log` `[comfy]` + DiagLog `comfy error`; DiagLog
  `comfy <archivo> workflow=… prompt=… Nms` por lectura real.
- Regresión: `tools/ComfyProbe` (binarios sintéticos armados en memoria, portados de los tests de
  mediatagger + NaN + caché). `dotnet run --project tools/ComfyProbe -- <archivos>` además relee
  archivos reales (control a mano; nunca se copian al repo).

### Metadata de ComfyUI — explorador (ⓘ en la cabecera) — `Controls/Comfy/`

`SectorNode.Comfy` (runtime: no se persiste, no viaja en `MediaSnapshot`; `Unload` la suelta, `Remount`
la conserva para que la tira no parpadee) se lee al cargar cada clip/imagen, fuera del hilo de UI y con
caché. El ⓘ (U+24D8, verificado en "Segoe UI Symbol") aparece SOLO si el archivo trae grafos.
- Abre `ComfyInspectorWindow`: ventana PROPIA no modal (⚠ es la forma de esquivar el airspace: nada sobre
  el video), una por archivo (abrirla de nuevo la trae al frente), con dueño = la ventana principal
  (`BeginFastClose` cierra las `OwnedWindows` antes de esconderse: esconder al dueño no las esconde).
- Pestañas Workflow / Prompt (abre en Prompt si está), árbol perezoso (`JsonTreeNode`, portado de
  mediatagger), búsqueda en claves y valores (`JsonTreeSearch`; Enter/F3 siguiente, Shift anterior,
  Ctrl+F, Esc limpia y después cierra), detalle con valor entero + ruta, Copiar valor / Copiar JSON
  (`SetDataObject(..., copy: true)`; portapapeles ocupado = mensaje, no excepción).
- **Fijar campos**: checkbox en cada input LITERAL de un nodo del **Prompt** (raíz → nodo → `inputs` →
  input). ⚠ Identidad = **(class_type, input)** (`ComfyFieldKey`, "KSampler › steps"), NUNCA una ruta
  JSON ni el id/título del nodo: cambian de un workflow a otro. Los links `["id", slot]` no se fijan. El
  **Workflow es solo lectura** (widgets posicionales, sin nombre); mapearlos por `inputs[].widget.name`
  se descartó por poco confiable. Un archivo con solo Workflow lo dice en la pista de la pestaña.
- La lista vive en `ComfyFieldPicks` (estática, del DOCUMENTO). ⚠ Su evento estático `Changed` solo lo
  escuchan MainWindow y los exploradores ABIERTOS (`Detach` en `Closed`); tildar un campo tilda el mismo
  en los otros nodos de esa clase y en los otros exploradores.
- Regresión: `ComfyProbe` 8–9 (árbol, búsqueda, identidad, sincronía, Detach). La ventana NO tiene prueba
  automática.

### Campos de ComfyUI fijados sobre cada media — `ComfyFields` + `SectorView.SyncComfyFields`

Lo tildado en el explorador se ve en TODA media (pestañas + panel) que lo tenga, en la tira de
información (la misma fila de la nota, debajo de ella): `label: valor` compactos en un `WrapPanel`.
- ⚠ Nunca sobre el video (airspace): misma fila propia que la nota; sin nota ni campos, colapsada.
- Lista del DOCUMENTO (`ComfyFieldPicks`, como `SlideshowSeconds`): `"ComfyFields": [{"Node","Input"}]`
  en la raíz SOLO si no está vacía, normalizada (`ComfyFields.Normalize`: sin vacíos ni repetidos, en
  orden) al escribir y al leer; pasa por `SerializeDocument`/`MatchesFile`/`SaveTo` → fijar, soltar o
  reordenar es cambio sin guardar. "Nuevo" la vacía, "Abrir" la toma del archivo.
- Al cambiar la lista, MainWindow rearma TODAS las tiras recorriendo el árbol visual
  (`SectorView.RefreshComfyFields`) — ⚠ las vistas no se cuelgan del evento estático (las retendría).
- `ComfyFields.Resolve(prompt, lista)`: por cada campo, los nodos con ese class_type que tienen ese input,
  ordenados por id numérico; varios → `steps: 20 / 8`. Etiqueta = input, o `Nodo › input` si dos campos
  comparten nombre de input. Un campo que la media no tiene no se muestra. Strings en una línea, números
  y bools tal cual; recorte a 260 px con "…" y tooltip con todo.
- Links: ⚠ link = `["id" (STRING), slot entero]` (un `[4, 1]` numérico es literal). Se sigue hasta 2
  saltos (best effort): en el nodo apuntado, el input literal del MISMO nombre; si no, su ÚNICO literal;
  si no tiene literales y un solo link, se sigue. Si es ambiguo: `→ nodo N` (no se inventa cuál).
- Se parsea el Prompt en el hilo de UI SOLO al cambiar la lista o el clip (decenas de KB), nunca en el tick.
- Regresión: `ComfyProbe` 10 (resolución, links, etiquetas, lista), `BoardProbe` 34 (persistencia y "•").
  La tira NO tiene prueba automática.

### ⚠ Nunca asignes valor local a una DP con binding OneWay

Destruye el binding para siempre (bug: playhead clavado tras el primer click). `LoopTimeline` no es
dueña del tiempo: el click solo dispara `SeekRequested`. `PositionMsProperty` **sin**
`BindsTwoWayByDefault` (`LoopStartMs`/`LoopEndMs` sí). Regresión: `tools/LoopProbe`.

### Capa de render

**Todo lo que toca `VideoView` vive en `Controls/SectorView.xaml.cs` y en ningún otro lado.**
⚠ El player se desengancha (`Player = null` → `SyncRender`) ANTES de liberarse. `BoardView.Rebuild()`
llama `SectorView.Detach()` en cada vista vieja; el `MediaPlayer` vive en el `SectorNode` y sobrevive.

### ⚠ Cierre rápido

`MediaPlayer.Stop()` bloquea 100–500 ms por player. Se resuelve con:
- `VlcEngine.Release(player)`: Stop + Dispose en paralelo, hilos `LongRunning` (no pool).
- `MainWindow.BeginFastClose`: la ventana se **esconde** ya y se **cierra** recién cuando terminaron
  los Stop (cerrar antes destruye HWND con vouts vivos). Postergado una vuelta del Dispatcher (no se
  puede esconder desde `Closing`); termina en `finally`.
- `VlcEngine.WhenReleased()` con techo `ReleaseTimeout` (3 s). `Shutdown` no libera `LibVLC` si vence.
- ⚠ `Remount` **no** re-monta un clip pendiente (`_pending != null`): cargaba cada archivo dos veces
  al abrir. Regresión: `RestartProbe` caso 4; cierre: `tools/test-close.ps1` (8 sectores, umbral 400 ms).

### Pestañas (`Board/BoardTab.cs`)

`BoardTab` = `BoardViewModel` + `BoardView` + nombre. La vista se crea UNA vez.
- ⚠ **Se cambia por `Visibility`** (inactiva `Collapsed`), todas apiladas en `BoardHost`. **No es un
  `TabControl`** (descarga el contenido = destruye los `VideoView`). Cambio medido en 4–12 ms, 0 reaperturas.
- Pestaña de fondo **suspendida**: `Freeze` (mira también `IsPlaying` propio: un clip en Opening da
  `player.IsPlaying == false`), latido detenido, Play espera superficie visible
  (`StartWhenSurfaceReady` en `IsVisibleChanged`), y `Thaw` → `Reanchor` (si no, el TickCount viejo
  inventa 600 ms y dispara loops). Un `DragCompleted` con board suspendido no descongela.
- Abrir un archivo de varias pestañas: solo la activa decodifica; las demás quedan pendientes.
- Límites conocidos: primera vista de una pestaña de fondo 0,7–3,5 s; pestaña pausada ~90–230 ms/s de
  CPU; F11 escondiendo la tira no está verificado.

**Un archivo = TODAS las pestañas** (decisión del usuario). Ruta, foto guardada y "¿cambios?" viven en
`MainWindow` (región "Documento"). Agregar (`Ctrl+T`, nombre "Board N" con menor N libre vía
`BoardTab.NextDefaultName`), quitar (`Ctrl+W`, sin preguntar), reordenar y renombrar son cambios sin
guardar. **La pestaña activa se persiste (`ActiveTab`) pero NO es cambio sin guardar.**
- Renombre: click afuera confirma vía `OnWindowPreviewMouseDown` y `Deactivated` (`LostKeyboardFocus`
  no alcanza). Mientras hay `TextBox` enfocado, los atajos se saltean.

**Reordenar** (`Board/TabOrder.cs`, puro; única operación `MainWindow.MoveTab`, que mueve la colección
`_tabs` y nada más — ninguna `BoardView` se re-parenta). Captura de mouse, no `DoDragDrop`.
- ⚠ Captura la **lista** (`TabList`), no la pestaña (salir del árbol visual pierde la captura).
- Reordena en vivo al cruzar la mitad de la vecina; orden decidido con posición sin recortar.
- ⚠ `Active = true` ANTES de `CaptureMouse` (MouseMove sintético reentrante).
- `Esc` o perder la captura cancela; solo cuenta el `LostMouseCapture` de la lista.
- Regresión: `tools/test-tab-reorder.ps1` (necesita escritorio quieto; sale 2 si no). El re-parentado
  solo se detecta por `BoardView.OnVisualParentChanged` → `viewreparent` en DiagLog.

**`DiagLog`** (`DiagLog.cs`): apagado salvo `AMPZ_DIAG_LOG=<archivo>`. Líneas: `switch`, `open`,
`audio`, `audiostate` (readback sin escribir, ~2 s), `move`, `tabdrag`, `viewreparent`, `freeze`,
`play`, `pppos`, `zoom`. Regresión pestañas: `tools/test-tabs.ps1` (el "•" se compara como `[char]0x2022`:
`.ps1` sin BOM).

### Panel fijado (`Board/PinnedDock.cs`)

📌 manda un sector al panel a la **izquierda**; en el panel, 📌 lo desfija.
- ⚠ **`DockHost` es HERMANO de `BoardHost`, nunca hijo**: un cambio de pestaña jamás pausa, congela ni
  reconstruye el panel.
- El panel es un `BoardViewModel` con `IsDock = true` (latido propio, mismos `SectorView`). Siempre
  pila vertical sin partir, alturas iguales. Sin contenido: columna y divisor en ancho 0.
- Fijar/desfijar mueven `MediaSnapshot` (un re-montaje). Desfijar vuelve a la pestaña activa: llena el
  sector seleccionado (o el último recordado) si está vacío, si no lo parte. El intercambio por
  arrastre funciona entre panel y pestaña.
- Divisor pestañas ↔ panel congela ambos lados (`Begin/EndExternalResize`).
- Una sola selección en la app (`OnBoardSelectionChanged`); ⚠ `ClearSelection` recuerda el último.
- Solo = pestaña activa + panel. El panel ignora el volumen general (suena a master 100).
- Persistencia: `"Dock": { "Width", "Sectors": [...] }`, ancho como proporción 0.1–0.8 (4 decimales).
  ⚠ Panel vacío se escribe **AUSENTE** (si no, todo v2 viejo se leería modificado).
- Límites: fijar/desfijar re-monta los otros clips del board que cambia de forma; vaciar con ⏏ el
  último lo esconde en ≤ 0,5 s.
- Regresión: `BoardProbe` 12–17, `tools/test-dock.ps1`.

### ⚠ Bugs ya cazados — no los revivas

1. **`Play()` sin HWND → VLC abre su propia ventana.** `SectorNode.Load()` no reproduce: deja `_pending`;
   la vista dispara `StartPending()` con la superficie lista (`StartWhenSurfaceReady`, prioridad
   Background). Síntoma: ventana con `owner=0x0`.
2. **Leer `sector.Parent` después de crear el `SplitNode`** (el constructor lo reasigna → árbol
   apuntándose a sí mismo). Guardar `previousParent` ANTES.
3. **`DragLeave` burbujea desde hijos** → velo de drop parpadea. Velo con `IsHitTestVisible="False"` +
   chequeo de geometría en `OnDragLeave`.
4. **Un `MediaPlayer` no cambia de ventana de salida en caliente.** `Rebuild()` → `Remount()` con
   `:start-time` en el Media (no seek post-Play), formateado con `InvariantCulture` (coma decimal = basura).
5. **Las opciones del `Media` sobreviven a `Stop()`+`Play()`** (el `:start-time` viejo reaparecía en el
   loop). `RestartFrom(ms)` construye un `Media` NUEVO. Regresión `tools/test-restart.ps1`: medir con
   ventana fija ~900 ms y comparar por cercanía, no en el instante del reinicio.
6. **HWND ocupado también saca el video afuera** (`drawable: HWND … is busy`: el Stop async del player
   viejo no soltó el vout). `StartWhenSurfaceReady` espera `VlcEngine.WhenReleased()`; `TogglePlay` no
   adelanta pendientes con liberaciones en curso. No volver al Stop sincrónico.
   Regresión: `tools/test-replace.ps1`.

### Mover media entre sectores = INTERCAMBIAR (`BoardViewModel.SwapMedia`)

Soltar sobre ocupado reacomoda, no destruye. Viaja `SectorNode.MediaSnapshot` (path, posición,
markers, volumen, mute, ping-pong, efecto de foto, nota), **nunca el `MediaPlayer`** (atado a su HWND). ⚠ Tomar las DOS fotos
antes de restaurar ninguna. Asa = cabecera (con umbral de arrastre, botones excluidos). ⚠ El origen
viaja en un campo estático (`SectorView._dragSource`), no en el `DataObject` (COM); se limpia en `finally`.

### Audio por sector

- Volumen 0..100 y mute por sector, persistidos y viajan con el clip. Mute ≠ volumen 0 (`MediaPlayer.Mute`).
- ⚠ VLC no acepta volumen hasta que existe la salida: `ApplyAudio` se llama al cambiar la propiedad, en
  `StartPending` y en el tick donde aparece la duración.
- **Solo** (Shift+click en mute, `BoardViewModel.Solo`): solo toca mutes, saltea sin audio
  (`HasAudio`). ⚠ Interceptado en `PreviewMouseLeftButtonDown` con `Handled` (si no, el ToggleButton
  pelea).
- **Volumen general**: ESCALA, nunca pisa: `round(sector × master / 100)` (`EffectiveVolume`, pura).
  Por board, **empujado** a cada sector (`BoardMasterVolume`) en cada punto de entrada (`Split`,
  `ReplaceRoot`). Persistido por pestaña **solo si ≠ 100**. No viaja en el snapshot.
- ⚠ **`--aout=directsound`** (`VlcEngine.Create`): con WASAPI el volumen/mute es de la sesión del
  PROCESO y gana el último. Regresión: `tools/test-audio.ps1` con `audiostate` (la línea `audio` lee
  justo tras escribir y no puede ponerse roja).

### Drag & drop y formatos

- La **cabecera** es drop target garantizado (el HWND puede tragarse el drop). No la saques.
- Se toma un solo archivo (el primero soportado).
- GIF va por VLC (`Media/MediaKind.cs`): el `Image` de WPF no anima.
- Audio: lista propia en `MediaKinds` (ver "Archivos de audio"); el filtro del diálogo suma el grupo
  "Audio" solo (`DialogFilter` se DERIVA de las listas: no escribirlo a mano).

---

## Persistencia — ⚠ ARRANQUE LIMPIO

**Sin estado propio**: nada en `%APPDATA%`, nada se restaura; arrancar = board vacío. Decisión del
usuario (misma regla que su otra app; la sesión hasta v1.2.0 generaba tres reglas especiales). No
reintroducir autoguardado, "último board", recientes ni recuperación.

⚠ **No hay autoguardado, tampoco al cerrar.** Solo escribe Guardar / `Ctrl+S` / `Ctrl+Shift+S` / el
"Guardar" del aviso. Una prueba que "cierra y compara el `.mboard`" no prueba nada: guardar
explícitamente o usar `BoardStore` desde `tools/BoardProbe`.

| Archivo | Dónde | Contenido |
|---|---|---|
| `*.mboard` | donde quiera el usuario | Todas las pestañas, panel fijado y pestaña activa. |
| `ampz-crash.log` | junto al exe | Por si el problema es el perfil del usuario. |

### Cambios sin guardar (`MainWindow.ConfirmDiscardChanges`)

Es lo que hace seguro no tener sesión. Guarda cerrar / Nuevo / Abrir con UN aviso por el archivo
(Guardar / No guardar / Cancelar; `Save`/`SaveAs`/`Write` devuelven `bool`). Sin archivo y en blanco no
pregunta (un aviso innecesario se aprende a ignorar).
- **No hay flag dirty** (`BoardStore.MatchesFile`): serializa y compara contra el archivo
  **normalizado** (`ReadSnapshot`), sin `ActiveTab`.
- ⚠ Un archivo VIEJO recién abierto no puede leerse modificado: se normaliza a v2 con la MISMA
  `ParseFile` de la carga. Regresión: `BoardProbe` 8–10.
- Título con "•" si hay cambios, refrescado cada 500 ms.

### Formato `.mboard` v2 (`BoardStore`, con DTOs propios)

```
{ "Version": 2, "ActiveTab": 0, "SlideshowSeconds": 25, "ComfyFields": [ { "Node": "KSampler", "Input": "steps" } ], "Tabs": [ { "Name": "Board 1", "MasterVolume": 40, "Root": {…} } ], "Dock": {…} }
```

- Se escribe siempre v2. El formato viejo (árbol en la raíz, master en el nodo raíz) se lee como UNA
  pestaña con el nombre del archivo.
- ⚠ El formato se detecta mirando el JSON (`Tabs`/`Version` en la raíz), no con try/catch: un v2 roto
  leído como viejo cargaría vacío y pisaría el bueno. v2 sin pestañas = corrupto.
- Campos opcionales (`MasterVolume` ≠ 100, `PingPong: true`, `PhotoEffect` ≠ None, `Note` con texto, `Dock`, `SlideshowSeconds` ≠ 10, `ComfyFields` no vacía) se escriben solo si difieren del
  default, para que archivos viejos comparen igual.

### ⚠ Archivo ausente: la referencia NO se descarta

Sector con archivo inexistente conserva path y markers (`MissingPath`/`IsMissing`), estado ámbar y
"Buscar el archivo…". Si se vaciara, el "¿guardar?" al cerrar confirmaría la pérdida. `Relink` conserva
markers; reemplazar los resetea. Todo pasa por `SectorNode.Adopt`.
Regresión: `BoardProbe` caso 3 y `tools/test-missing.ps1`. ⚠ Los `.mboard` de prueba se generan con
`ConvertTo-Json` (backslashes sin escapar = "board corrupto").

### Extensión `.mboard` (`Persistence/BoardFile.cs`)

Asociación en **HKCU** `Software\Classes` (`AmpzMediaBoard.Board.1`, comando `"<exe>" "%1"` — ⚠ `%1`
entre comillas). Se registra sola solo si no había asociación; botón "Asociar .mboard" para repuntar.
`SHChangeNotify(SHCNE_ASSOCCHANGED)` tras escribir. El doble click llega por `e.Args`; se toma UN archivo.

### ⚠ Multi-instancia es intencional — sin mutex

Varios boards en varias ventanas es un caso de uso buscado. Instancias independientes.

### Título: board primero, marca al final (`MainWindow.UpdateTitle`)

`<archivo> • — AMB`. La taskbar trunca por la derecha. ⚠ `Ampz MediaBoard` a secas es el caption de los
`MessageBox`: si una prueba lo lee como título, hay un diálogo modal abierto.

---

## Atajos

| Tecla | Acción |
|---|---|
| `Espacio` | Pausar / reanudar TODOS los clips (pestaña activa + panel; no corta "correr una vez") |
| `A` / `B` | Marker de inicio / fin en el playhead |
| `L` | Prender/apagar loop |
| `F` | Expandir / restaurar el sector seleccionado (también ⤢); `Esc` restaura |
| Rueda sobre el track | Zoom del track alrededor del cursor; Shift+rueda: correr la ventana |
| Rueda sobre la imagen | Zoom de la foto/video alrededor del cursor; arrastrar: mover (solo con zoom) |
| `0` | Zoom del sector seleccionado a 1× (también click en el chip "N×") |
| `-` / `+` | Velocidad global más lenta / más rápida (0,25×–2×; también la barra) |
| `1` | Velocidad global a 1× (también click en el valor de la barra) |
| `P` | Loop ida y vuelta (también ⇄) |
| `Ctrl+T` / `Ctrl+W` | Agregar / quitar pestaña (sin preguntar). También `+`, ×, click del medio |
| doble click en pestaña | Renombrar (Enter / click afuera confirma, Esc cancela) |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Pestaña siguiente / anterior |
| `Ctrl+Shift+RePág/AvPág` | Mover pestaña (también arrastrándola) |
| `Ctrl+1`…`Ctrl+8`, `Ctrl+9` | Ir a pestaña N; `Ctrl+9` = última |
| Shift+click en mute | Solo |
| `Ctrl+N` / `Ctrl+O` | Nuevo / Abrir (reemplazan el documento, con aviso) |
| `Ctrl+S` / `Ctrl+Shift+S` | Guardar / Guardar como |
| `Ctrl+V` | Cargar el archivo del portapapeles en el sector seleccionado |
| doble click en sector | Copiar el path |
| `Ctrl+E` | Distribuir |
| `Ctrl+R` | Correr todo una vez (pestaña activa + panel) |
| `Ctrl+P` | Slideshow: recorrer las pestañas (también ▶ en la barra; `Esc` o cambio manual lo detiene) |
| `F11` / `Esc` | Pantalla completa / salir (`Esc` sale antes de una expansión y del slideshow) |
| `F1` / `?` | Popup de atajos (no en pantalla completa) |

- Atajos en `PreviewKeyDown` (en `KeyDown` un botón enfocado se come el Espacio).
- **Ayuda = Popup** (`HelpPopup`, lista en `MainWindow.ShortcutHelp`: agregar un atajo = sumarlo ahí).
  ⚠ No volver a una línea de texto fija en la barra (se encimaba con los botones). ⚠ Popup y no
  overlay: es ventana propia, queda sobre los HWND de video.
- **Pantalla completa**: guarda y restaura `WindowStyle`/`WindowState`/`ResizeMode`. ⚠ `Normal` antes de
  `Maximized` (si no, la taskbar queda encima). ⚠ `F11`/`Esc` antes del guard de "sector seleccionado";
  `Esc` solo `Handled` en pantalla completa. Cambiar `WindowStyle` no recrea el HWND.
- **Markers a saltos grandes no es bug**: paso = duración/ancho. Precisión vía `A`/`B` o Shift+arrastre
  (`FineMsPerPixel = 10`, topeado a `normal/4`).
- **Doble click = copiar path** (`CopyPathToClipboard`, `SetDataObject(..., copy: true)`). Llega también
  sobre el video (medido). Excluye controles interactivos y sectores vacíos. Regresión:
  `tools/test-doubleclick.ps1` (clip `mandelbrot` que se mueve en todo el cuadro; sale 2 sin escritorio).
- **Tres formas de cargar un clip**, todas por `SectorNode.Adopt`: arrastrar, botón carpeta (acepta pegar
  un path) y `Ctrl+V` (lista de archivos **o** texto con comillas). Filtro del diálogo derivado de
  `MediaKinds`.
- **Partir es solo por los botones de la cabecera del sector** (sin ambigüedad de "¿cuál?"). Distribuir
  sí vive en la barra: actúa sobre todo el board.

---

## Estructura

| Carpeta | Contenido |
|---|---|
| `Layout/` | `LayoutNode`, `SplitNode`, `SectorNode` |
| `Board/` | `BoardViewModel`, `BoardView`, `BoardTab`, `TabOrder`, `PinnedDock`, `RunOnce`, `PlayAll`, `Slideshow` |
| `Media/` | `VlcEngine`, `MediaKind`, `PingPongMath`, `PingPongRenderer`, `PhotoEffect`, `WaveformMath`, `WaveformExtractor`, `PlaybackSpeed` |
| `Media/Comfy/` | Lector de metadata de ComfyUI: `ComfyMetadataReader` (+ caché), lectores PNG/EXIF/MP4/Matroska, `ComfyJson`, `ComfyFields` (campos fijados) |
| `Controls/` | `SectorView` (capa de render), `LoopTimeline`, `TimelineZoom`, `ImageZoom` |
| `Controls/Comfy/` | Explorador de ComfyUI: `ComfyInspectorWindow`, `ComfyInspectorViewModel`, `JsonTreeNode`, `JsonTreeSearch` |
| `Persistence/` | `AppPaths`, `BoardStore`, `BoardFile` |
| raíz | `App`, `MainWindow`, `DiagLog`, íconos |
| `tools/` | Scripts y pruebas (abajo) |

**Pruebas** (`tools/`):
- Sondas `dotnet run`, salen 0/1: `LoopProbe` (binding del playhead), `BoardProbe` (swap, persistencia,
  ausente, distribuir, solo, master, pestañas, reorden, panel, ping-pong puro, expandir, correr una vez, slideshow, efecto de foto, audio, onda pura, zoom del track, zoom de la imagen, Espacio pausa todo, velocidad global, nota por sector, campos de ComfyUI fijados), `RestartProbe` (reinicio
  del loop y velocidad, toca VLC; `-- <clip>`), `PingPongProbe` (ffmpeg real: ping-pong y onda del audio), `ComfyProbe` (lector de ComfyUI sobre binarios sintéticos, explorador y campos fijados, sin ventana). `WarmupProbe` **mide**, no testea.
- `test-*.ps1` contra la app corriendo: missing, loop, restart, close, tabs, tab-reorder, dock, audio,
  replace, pingpong, warmup, fullscreen, doubleclick, multi, boardfile. Código **2** = no se pudo medir
  (escritorio ocupado/bloqueado), no es verde ni rojo.
- ⚠ `test-boardfile.ps1` repunta la asociación `.mboard` a **Debug**: después, "Asociar .mboard" desde el
  Release.
- ⚠ `test-fullscreen.ps1` falla también en la base (el F11 por keystroke no llega).
- Otros: `make-ico.ps1`, `fetch-ffmpeg.ps1`, `build-installer.ps1`.

---

## Convenciones

- Comentarios en español, densos, orientados al *por qué*.
- **Todo test de regresión se ve FALLAR antes de creerle** (revertir el fix, confirmar rojo, restaurar).
  Ya pasó dos veces que una sonda pasaba contra el código roto.
- `Load()`/`Save()` con try/catch: un JSON corrupto o disco lleno nunca tumban la app.
- La capa de render no se desparrama: el video se toca solo en `SectorView`.
