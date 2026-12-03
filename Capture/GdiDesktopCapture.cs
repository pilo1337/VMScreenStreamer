using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Capture;

/// <summary>
/// Desktop-Aufnahme per GDI. Auf CPU-Sparsamkeit ausgelegt:
/// zeichnet direkt in den Puffer des <see cref="SharedFrame"/> (keine Zwischenbitmap, keine zweite Kopie),
/// nimmt nur auf, solange jemand zuschaut (<see cref="DemandProvider"/>), erkennt unveränderte Bilder
/// und senkt die Aufnahmerate, wenn der Bildschirm ruht (<see cref="IdleFps"/>).
/// </summary>
public sealed class GdiDesktopCapture : IDisposable
{
    private readonly object _stateLock = new();

    private string? _selectedDeviceName;

    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _captureTask;

    private DxgiDuplicator? _dxgi;
    private long _dxgiRetryAfter;
    private bool _dxgiWarned;
    private volatile bool _dxgiReset;

    private int _framesCaptured;
    private Exception? _lastError;

    // Bildschirmgröße nicht bei jedem Bild neu erfragen (Screen.AllScreens ist vergleichsweise teuer).
    private Rectangle _cachedBounds;
    private Rectangle? _cachedRegionRelative; // Bildausschnitt relativ zum Bildschirm (null = ganzer Bildschirm)
    private long _cachedBoundsTicks;

    /// <summary>Bildausschnitt relativ zur linken oberen Ecke des gewählten Bildschirms; null = ganzer Bildschirm.</summary>
    private sealed record CaptureArea(Rectangle Rect);

    private volatile CaptureArea? _area;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _captureTask is { IsCompleted: false };
        }
    }

    public int FramesCaptured => Volatile.Read(ref _framesCaptured);

    public Exception? LastError => _lastError;

    /// <summary>
    /// Liefert die aktuell gewünschte Bildrate; 0 = niemand schaut zu, nicht aufnehmen.
    /// Wird vor jedem Bild abgefragt. Ohne Provider läuft die Aufnahme mit der beim Start genannten Rate.
    /// </summary>
    public Func<int>? DemandProvider { get; set; }

    /// <summary>Bilder mit dem vorherigen vergleichen und als <see cref="SharedFrame.Unchanged"/> markieren.</summary>
    public bool DetectUnchangedFrames { get; set; } = true;

    /// <summary>
    /// Aufnahmerate, auf die gesenkt wird, sobald sich der Bildschirm etwa eine Sekunde lang nicht geändert hat.
    /// Sobald sich etwas ändert, läuft die Aufnahme sofort wieder mit voller Rate. 0 = nie senken.
    /// </summary>
    public int IdleFps { get; set; } = 5;

    /// <summary>"Gdi" (Standard) oder "Dxgi" (Desktop Duplication; fällt bei Problemen automatisch auf GDI zurück).</summary>
    public string CaptureMethod { get; set; } = "Gdi";

    /// <summary>Bezeichnung der Quelle für das Log (bei mehreren gleichzeitigen Aufnahmen).</summary>
    public string Label { get; set; } = "";

    /// <summary>
    /// Wird für jedes aufgenommene Bild im Capture-Thread ausgelöst. Der Handler darf das Bild
    /// nur über AddRef/Release über den Aufruf hinaus behalten und muss schnell zurückkehren.
    /// </summary>
    public event Action<SharedFrame>? FrameReady;

    public GdiDesktopCapture(string? selectedDeviceName = null)
    {
        _selectedDeviceName = selectedDeviceName;
    }

    public void SelectDisplay(string? deviceName)
    {
        _selectedDeviceName = deviceName;
        _cachedBoundsTicks = 0; // Größe beim nächsten Bild neu bestimmen
        _dxgiReset = true;      // DXGI-Ausgabe beim nächsten Bild neu wählen
    }

    /// <summary>true, wenn nur ein Bildausschnitt statt des ganzen Bildschirms aufgenommen wird.</summary>
    public bool HasRegion => _area != null;

    /// <summary>
    /// Nimmt nur den angegebenen Ausschnitt auf. <paramref name="areaRelativeToScreen"/> liegt relativ zur linken oberen
    /// Ecke des Bildschirms <paramref name="displayDeviceName"/>. Wirkt sofort, auch während das Streaming läuft.
    /// </summary>
    public void SetRegion(string displayDeviceName, Rectangle areaRelativeToScreen)
    {
        _selectedDeviceName = displayDeviceName;
        _area = new CaptureArea(areaRelativeToScreen);
        _cachedBoundsTicks = 0;
        _dxgiReset = true;
    }

    /// <summary>Nimmt wieder den ganzen Bildschirm auf.</summary>
    public void ClearRegion()
    {
        _area = null;
        _cachedBoundsTicks = 0;
        _dxgiReset = true;
    }

    public Screen GetSelectedScreen()
    {
        var screens = Screen.AllScreens;

        if (screens.Length == 0)
            throw new InvalidOperationException("Es wurde kein Bildschirm gefunden.");

        if (!string.IsNullOrWhiteSpace(_selectedDeviceName))
        {
            var selected = screens.FirstOrDefault(
                s => string.Equals(
                    s.DeviceName,
                    _selectedDeviceName,
                    StringComparison.OrdinalIgnoreCase));

            if (selected != null)
                return selected;
        }

        return Screen.PrimaryScreen ?? screens[0];
    }

    public Size GetDesktopSize()
    {
        return GetSelectedScreen().Bounds.Size;
    }

    /// <summary>Einzelnes Bild als Bitmap (für Tests/Screenshots; der Streaming-Pfad nutzt das nicht).</summary>
    public Bitmap CaptureFrame()
    {
        var bounds = GetSelectedScreen().Bounds;

        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);

        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                bounds.Left,
                bounds.Top,
                0,
                0,
                bounds.Size,
                CopyPixelOperation.SourceCopy);
        }

        return bitmap;
    }

    /// <summary>Startet die kontinuierliche Bildschirmaufnahme.</summary>
    public Task StartAsync(int framesPerSecond = 15)
    {
        if (framesPerSecond < 1 || framesPerSecond > 60)
            throw new ArgumentOutOfRangeException(
                nameof(framesPerSecond),
                "Die Bildrate muss zwischen 1 und 60 FPS liegen.");

        lock (_stateLock)
        {
            if (_captureTask is { IsCompleted: false })
                return Task.CompletedTask;

            _cancellationTokenSource?.Dispose();

            _cancellationTokenSource = new CancellationTokenSource();

            _lastError = null;
            Interlocked.Exchange(ref _framesCaptured, 0);

            var token = _cancellationTokenSource.Token;

            _captureTask = Task.Run(
                () => CaptureLoopAsync(framesPerSecond, token),
                token);
        }

        return Task.CompletedTask;
    }

    /// <summary>Beendet die kontinuierliche Bildschirmaufnahme.</summary>
    public async Task StopAsync()
    {
        Task? task;
        CancellationTokenSource? cts;

        lock (_stateLock)
        {
            task = _captureTask;
            cts = _cancellationTokenSource;

            cts?.Cancel();
        }

        if (task != null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // Reguläres Beenden.
            }
        }

        lock (_stateLock)
        {
            if (ReferenceEquals(_captureTask, task))
            {
                _captureTask = null;
                _cancellationTokenSource?.Dispose();
                _cancellationTokenSource = null;
            }
        }
    }

    private Rectangle GetBounds()
    {
        var now = Stopwatch.GetTimestamp();

        if (_cachedBoundsTicks == 0 || now - _cachedBoundsTicks > Stopwatch.Frequency)
        {
            var screen = GetSelectedScreen().Bounds;
            var area = _area;

            _cachedBounds = screen;
            _cachedRegionRelative = null;

            if (area != null)
            {
                // Auf den Bildschirm begrenzen (z. B. nach einer Auflösungsänderung) und gerade Maße erzwingen (YUV420).
                var relative = Rectangle.Intersect(area.Rect, new Rectangle(0, 0, screen.Width, screen.Height));
                relative = new Rectangle(relative.X, relative.Y, relative.Width & ~1, relative.Height & ~1);

                if (relative.Width >= 16 && relative.Height >= 16)
                {
                    _cachedRegionRelative = relative;
                    _cachedBounds = new Rectangle(screen.X + relative.X, screen.Y + relative.Y, relative.Width, relative.Height);
                }
            }

            _cachedBoundsTicks = now;
        }

        return _cachedBounds;
    }

    /// <summary>Zeichnet den Bildschirm direkt in den Puffer eines neuen <see cref="SharedFrame"/>.</summary>
    private SharedFrame GrabFrame()
    {
        var bounds = GetBounds();
        var frame = SharedFrame.Rent(bounds.Width, bounds.Height);

        try
        {
            // Die Bitmap ist nur ein Fenster auf den vorhandenen Puffer (kein Kopieren, keine neue Allokation).
            using var bitmap = new Bitmap(
                bounds.Width,
                bounds.Height,
                frame.Stride,
                PixelFormat.Format32bppArgb,
                frame.Pointer);

            using var graphics = Graphics.FromImage(bitmap);

            graphics.CopyFromScreen(
                bounds.Left,
                bounds.Top,
                0,
                0,
                bounds.Size,
                CopyPixelOperation.SourceCopy);

            frame.TimestampTicks = Stopwatch.GetTimestamp();
            return frame;
        }
        catch
        {
            frame.Release();
            throw;
        }
    }

    private async Task CaptureLoopAsync(int defaultFps, CancellationToken cancellationToken)
    {
        var frequency = Stopwatch.Frequency;
        var ticksPerMs = frequency / 1000.0;

        SharedFrame? previous = null;
        var staticFrames = 0;
        long contentId = 0;
        var next = Stopwatch.GetTimestamp();

        // Statistik für das Log (alle 10 s)
        var statsStart = next;
        long statFrames = 0, statUnchanged = 0, statIdle = 0, statGrabTicks = 0, statCompareTicks = 0;

        var lastErrorText = "";

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var fps = DemandProvider?.Invoke() ?? defaultFps;
                fps = Math.Min(fps, 60);

                if (fps <= 0)
                {
                    // Niemand schaut zu: nichts aufnehmen, Vergleichsbild freigeben.
                    previous?.Release();
                    previous = null;
                    staticFrames = 0;
                    DisposeDxgi(); // ruhende Duplication würde den Desktop Window Manager unnötig beschäftigen

                    await Task.Delay(100, cancellationToken);
                    next = Stopwatch.GetTimestamp();
                    continue;
                }

                try
                {
                    var grabStart = Stopwatch.GetTimestamp();
                    var frame = GrabFrameAuto(out var knownUnchanged);

                    if (frame == null)
                    {
                        // DXGI wird neu aufgebaut oder hat noch kein erstes Bild: kurz warten und neu versuchen.
                        await Task.Delay(50, cancellationToken);
                        next = Stopwatch.GetTimestamp();
                        continue;
                    }

                    var compareStart = Stopwatch.GetTimestamp();

                    var unchanged = false;

                    if (knownUnchanged.HasValue)
                    {
                        // DXGI meldet selbst, ob sich der Desktop geändert hat (kein Vergleich nötig).
                        unchanged = knownUnchanged.Value && DetectUnchangedFrames;
                    }
                    else if (DetectUnchangedFrames &&
                        previous != null &&
                        previous.Width == frame.Width &&
                        previous.Height == frame.Height)
                    {
                        var size = frame.Width * frame.Height * 4;
                        unchanged = frame.Buffer.AsSpan(0, size).SequenceEqual(previous.Buffer.AsSpan(0, size));
                    }

                    var compareEnd = Stopwatch.GetTimestamp();

                    frame.Unchanged = unchanged;

                    if (!unchanged)
                        contentId++;

                    frame.ContentId = contentId;
                    staticFrames = unchanged ? staticFrames + 1 : 0;

                    PublishFrame(frame);

                    // Als Vergleichsbild behalten (und dessen Vorgänger freigeben) oder gleich freigeben.
                    previous?.Release();
                    previous = null;

                    if (DetectUnchangedFrames)
                        previous = frame;
                    else
                        frame.Release();

                    Interlocked.Increment(ref _framesCaptured);
                    _lastError = null;
                    lastErrorText = "";

                    statFrames++;
                    statGrabTicks += compareStart - grabStart;
                    statCompareTicks += compareEnd - compareStart;
                    if (unchanged)
                        statUnchanged++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Z. B. gesperrter Bildschirm, UAC-Dialog (sicherer Desktop) oder Auflösungswechsel:
                    // nicht beenden, sondern kurz warten und es erneut versuchen.
                    _lastError = ex;

                    if (ex.Message != lastErrorText)
                    {
                        lastErrorText = ex.Message;
                        Log.Warning($"Bildschirmaufnahme fehlgeschlagen, neuer Versuch folgt: {ex.Message}");
                    }

                    _cachedBoundsTicks = 0;
                    await Task.Delay(500, cancellationToken);
                    next = Stopwatch.GetTimestamp();
                    continue;
                }

                // Rate senken, solange der Bildschirm ruht (reagiert beim ersten geänderten Bild sofort wieder).
                var idle = DetectUnchangedFrames && IdleFps > 0 && IdleFps < fps && staticFrames >= fps;
                if (idle)
                    statIdle++;

                next += frequency / (idle ? IdleFps : fps);

                var now = Stopwatch.GetTimestamp();
                var wait = next - now;

                if (wait > 0)
                    await Task.Delay(TimeSpan.FromSeconds((double)wait / frequency), cancellationToken);
                else
                    next = now; // im Rückstand: nicht aufholen, sondern neu aufsetzen

                if (now - statsStart >= 10 * frequency && statFrames > 0)
                {
                    var seconds = (now - statsStart) / (double)frequency;

                    Log.Debug($"Capture{(Label.Length > 0 ? " [" + Label + "]" : "")} ({(_dxgi != null ? "DXGI" : "GDI")}): {statFrames / seconds:F1} fps, Aufnahme {statGrabTicks / ticksPerMs / statFrames:F1} ms, " +
                             $"Vergleich {statCompareTicks / ticksPerMs / statFrames:F1} ms, " +
                             $"unverändert {100.0 * statUnchanged / statFrames:F0} %, im Ruhemodus {100.0 * statIdle / statFrames:F0} %");

                    statsStart = now;
                    statFrames = statUnchanged = statIdle = statGrabTicks = statCompareTicks = 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }
        catch (Exception ex)
        {
            _lastError = ex;
            Log.Error($"Bildschirmaufnahme beendet: {ex}");
        }
        finally
        {
            previous?.Release();
            DisposeDxgi();
        }
    }

    /// <summary>
    /// Nimmt ein Bild auf: über DXGI, wenn eingestellt und verfügbar, sonst über GDI.
    /// <paramref name="knownUnchanged"/> ist bei DXGI gesetzt (Windows meldet Änderungen selbst), bei GDI null.
    /// Gibt null zurück, wenn gerade kein Bild vorliegt (DXGI wird neu aufgebaut).
    /// </summary>
    private SharedFrame? GrabFrameAuto(out bool? knownUnchanged)
    {
        knownUnchanged = null;

        if (!TryEnsureDxgi())
            return GrabFrame();

        try
        {
            if (_dxgi!.TryGrab(out var newFrame))
            {
                knownUnchanged = false;
                return newFrame;
            }

            knownUnchanged = true;
            return _dxgi.CopyOfLast(); // null, solange es noch kein erstes Bild gab
        }
        catch (DxgiAccessLostException)
        {
            // Auflösungs-/Sitzungswechsel oder gesperrter Desktop: Duplication neu aufbauen.
            Log.Debug("DXGI: Zugriff verloren – Duplication wird neu aufgebaut.");
            DisposeDxgi();
            return null;
        }
        catch (Exception ex)
        {
            Log.Warning($"DXGI-Aufnahme fehlgeschlagen ({ex.Message}) – verwende vorübergehend GDI.");
            DisposeDxgi();
            _dxgiRetryAfter = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
            return GrabFrame();
        }
    }

    private bool TryEnsureDxgi()
    {
        if (!string.Equals(CaptureMethod, "Dxgi", StringComparison.OrdinalIgnoreCase))
            return false;

        if (_dxgiReset)
        {
            _dxgiReset = false;
            DisposeDxgi();
        }

        if (_dxgi != null)
            return true;

        if (Stopwatch.GetTimestamp() < _dxgiRetryAfter)
            return false;

        try
        {
            GetBounds(); // aktualisiert auch den Ausschnitt (_cachedRegionRelative)
            _dxgi = DxgiDuplicator.Create(GetSelectedScreen().DeviceName, _cachedRegionRelative);
            _dxgiWarned = false;
            Log.Info($"DXGI Desktop Duplication aktiv: {_dxgi.Description}");
            return true;
        }
        catch (Exception ex)
        {
            // Nicht verfügbar (z. B. Treiber, Sitzung, gesperrter Desktop): GDI nutzen und es später erneut versuchen.
            _dxgiRetryAfter = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;

            if (!_dxgiWarned)
            {
                _dxgiWarned = true;
                Log.Warning($"DXGI Desktop Duplication nicht verfügbar ({ex.Message}) – verwende GDI. Nächster Versuch in 30 s.");
            }
            else
            {
                Log.Debug($"DXGI weiterhin nicht verfügbar: {ex.Message}");
            }

            return false;
        }
    }

    private void DisposeDxgi()
    {
        _dxgi?.Dispose();
        _dxgi = null;
    }

    private void PublishFrame(SharedFrame frame)
    {
        var handler = FrameReady;

        if (handler == null)
            return;

        try
        {
            handler(frame);
        }
        catch (Exception ex)
        {
            Log.Error($"FrameReady-Handler: {ex}");
        }
    }

    public void Dispose()
    {
        // Auf dem Thread-Pool warten, sonst Deadlock mit dem UI-Thread (SynchronizationContext).
        Task.Run(StopAsync).GetAwaiter().GetResult();
    }
}
