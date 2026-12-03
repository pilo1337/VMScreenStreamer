using System.Drawing;
using System.Text.RegularExpressions;
using VmScreenStreamer.Audio;
using VmScreenStreamer.Capture;
using VmScreenStreamer.Encoding;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Verbindet die Desktop-Aufnahmen mit einem H.264-Encoder je Stream.
///
/// Automatikbetrieb (<see cref="StreamerSettings.AutoStreams"/>, Standard): Für jeden vorhandenen Bildschirm entsteht ein
/// Stream (/desktop1, /desktop2 …) und zusätzlich /roi für den gespeicherten Bildausschnitt – ist keiner gespeichert, zeigt
/// /roi den ersten Bildschirm komplett. Alle Encoder-Parameter kommen vom ersten Profil der settings.json (Vorlage).
/// Pro Bildschirm läuft genau eine Aufnahme; der ROI wird aus deren Bild ausgeschnitten (keine zweite Duplication
/// desselben Bildschirms). Die Encoder starten erst, wenn ein Client den jeweiligen Stream abruft.
///
/// Manueller Betrieb (AutoStreams=false): Jedes Profil hat eine Quelle (<see cref="StreamProfile.Source"/>); Profile mit
/// gleicher Quelle teilen sich eine Aufnahme.
///
/// Jedes aufgenommene Bild wird referenzgezählt (ohne Kopie) an die Encoder der Aufnahme verteilt. Jeder Encoder arbeitet
/// auf einem eigenen Thread und nimmt nur so viele Bilder, wie sein Profil verlangt.
/// </summary>
public sealed class EncoderPipeline : IAsyncDisposable
{
    private const string RoiPath = "/roi";

    private readonly GdiDesktopCapture _capture; // die Aufnahme der Tray-Auswahl (nur manueller Betrieb, Quelle "selection")
    private readonly StreamerSettings _settings;
    private readonly List<IFfmpegEncoder> _encoders = new();
    private readonly List<H264FileSink> _fileSinks = new();
    private readonly List<CaptureGroup> _groups = new();

    private RtspServer? _rtsp;
    private AacEncoder? _aacEncoder;
    private LoopbackAudioCapture? _audioCapture;

    private volatile IFfmpegEncoder[] _snapshot = Array.Empty<IFfmpegEncoder>();
    private volatile RoiTarget _roi = new("", null);

    /// <summary>Welcher Bildschirm und welcher Ausschnitt davon (null = ganzer Bildschirm) /roi gerade zeigt.</summary>
    private sealed record RoiTarget(string Device, Rectangle? Rect);

    /// <summary>Aufgelöste Bildquelle. <see cref="Configure"/> ist null für die Tray-Auswahl (nutzt die vorhandene Aufnahme).</summary>
    private sealed record SourceSpec(string Key, string Description, Action<GdiDesktopCapture>? Configure, string? Device = null);

    /// <summary>Ein Stream des Plans; <see cref="Source"/> null = ROI-Stream (Ausschnitt aus der Aufnahme des ROI-Bildschirms).</summary>
    private sealed record PlanEntry(StreamProfile Profile, SourceSpec? Source, string Description);

    /// <summary>Ein Encoder mit seiner Rolle in einer Aufnahme (ganzes Bild oder ROI-Ausschnitt).</summary>
    private sealed class View
    {
        public View(IFfmpegEncoder encoder, bool isRoi)
        {
            Encoder = encoder;
            IsRoi = isRoi;
        }

        public IFfmpegEncoder Encoder { get; }
        public bool IsRoi { get; }

        // Zustand des ROI-Ausschnitts (nur unter lock(view) benutzen).
        public SharedFrame? Previous;
        public Rectangle PreviousRect;
        public long ContentCounter;

        public void ResetCrop()
        {
            Previous?.Release();
            Previous = null;
        }
    }

    /// <summary>Eine Bildquelle mit ihrer Aufnahme und den Encodern, die davon gespeist werden.</summary>
    private sealed class CaptureGroup
    {
        private readonly Func<RoiTarget> _roiProvider;

        public CaptureGroup(SourceSpec source, GdiDesktopCapture capture, bool ownsCapture, Func<RoiTarget> roiProvider)
        {
            Source = source;
            Capture = capture;
            OwnsCapture = ownsCapture;
            _roiProvider = roiProvider;
        }

        public SourceSpec Source { get; }
        public GdiDesktopCapture Capture { get; }
        public bool OwnsCapture { get; }
        public List<View> ViewList { get; } = new();
        public volatile View[] Views = Array.Empty<View>();

        public void Publish() => Views = ViewList.ToArray();

        private bool RoiAppliesHere(RoiTarget roi) =>
            string.Equals(roi.Device, Source.Device, StringComparison.OrdinalIgnoreCase);

        public void OnFrame(SharedFrame frame)
        {
            var roi = _roiProvider();

            foreach (var view in Views)
            {
                if (!view.IsRoi)
                {
                    if (view.Encoder.IsActive)
                        view.Encoder.Submit(frame);

                    continue;
                }

                SubmitRoi(view, frame, roi);
            }
        }

        /// <summary>
        /// Schneidet den ROI aus dem Bild und übergibt ihn dem Encoder. Der Ausschnitt hat eine eigene Inhalts-Nummer
        /// (Änderungen außerhalb des ROI kosten den Encoder keine neue Umrechnung). Läuft unter lock(view), weil der ROI
        /// beim Wechsel des Bildschirms kurz von zwei Aufnahmen gleichzeitig angefragt werden kann.
        /// </summary>
        private void SubmitRoi(View view, SharedFrame frame, RoiTarget roi)
        {
            lock (view)
            {
                if (!view.Encoder.IsActive || !RoiAppliesHere(roi))
                {
                    view.ResetCrop();
                    return;
                }

                var bounds = new Rectangle(0, 0, frame.Width, frame.Height);
                var rect = Rectangle.Intersect(roi.Rect ?? bounds, bounds);

                // Gerade Maße (YUV420); zu kleine/ungültige Ausschnitte = ganzer Bildschirm.
                rect = new Rectangle(rect.X, rect.Y, rect.Width & ~1, rect.Height & ~1);

                if (rect.Width < 16 || rect.Height < 16)
                    rect = new Rectangle(0, 0, frame.Width & ~1, frame.Height & ~1);

                if (view.Previous != null && view.PreviousRect != rect)
                    view.ResetCrop(); // ROI neu festgelegt

                if (frame.Unchanged && view.Previous != null)
                {
                    // Bildschirm unverändert: letzten Ausschnitt mit neuem Zeitstempel erneut liefern (gleicher Takt im Datenstrom).
                    var repeat = view.Previous.CopyOf();
                    repeat.TimestampTicks = frame.TimestampTicks;
                    view.Encoder.Submit(repeat);
                    repeat.Release();
                    return;
                }

                var crop = SharedFrame.Rent(rect.Width, rect.Height);
                var rowBytes = rect.Width * 4;

                for (var y = 0; y < rect.Height; y++)
                {
                    System.Buffer.BlockCopy(
                        frame.Buffer, ((rect.Y + y) * frame.Width + rect.X) * 4,
                        crop.Buffer, y * rowBytes,
                        rowBytes);
                }

                crop.TimestampTicks = frame.TimestampTicks;

                var previous = view.Previous;
                var size = rowBytes * rect.Height;

                if (previous != null &&
                    crop.Buffer.AsSpan(0, size).SequenceEqual(previous.Buffer.AsSpan(0, size)))
                {
                    crop.ContentId = previous.ContentId;
                    crop.Unchanged = true;
                }
                else
                {
                    crop.ContentId = ++view.ContentCounter;
                }

                view.Previous?.Release();
                view.Previous = crop; // die Referenz des Erzeugers bleibt als Vergleichsbild
                view.PreviousRect = rect;

                view.Encoder.Submit(crop);
            }
        }

        /// <summary>Höchste Bildrate unter den aktiven Encodern dieser Quelle; 0 = niemand schaut zu.</summary>
        public int GetDemandedFps()
        {
            var roi = _roiProvider();
            var roiHere = RoiAppliesHere(roi);
            var fps = 0;

            foreach (var view in Views)
            {
                if (!view.Encoder.IsActive || (view.IsRoi && !roiHere))
                    continue;

                if (view.Encoder.TargetFps > fps)
                    fps = view.Encoder.TargetFps;
            }

            return fps;
        }

        /// <summary>Gibt die gehaltenen ROI-Bilder frei (erst aufrufen, wenn die Aufnahme gestoppt ist).</summary>
        public void ReleaseViews()
        {
            foreach (var view in ViewList)
            {
                lock (view)
                    view.ResetCrop();
            }
        }
    }

    public bool IsRunning { get; private set; }

    /// <summary>Die laufenden Encoder – hier klinkt sich der RTSP-Server über PacketReady ein.</summary>
    public IReadOnlyList<IFfmpegEncoder> Encoders => _snapshot;

    /// <summary>RTSP-URLs der laufenden Streams (leer, wenn der Server nicht läuft).</summary>
    public IReadOnlyList<string> RtspUrls => _rtsp?.Urls ?? Array.Empty<string>();

    /// <summary>Wie <see cref="RtspUrls"/>, aber mit Benutzer und Passwort in der Adresse (nur für die Zwischenablage).</summary>
    public IReadOnlyList<string> RtspUrlsWithCredentials => _rtsp?.UrlsWithCredentials ?? Array.Empty<string>();

    public EncoderPipeline(GdiDesktopCapture capture, StreamerSettings settings)
    {
        _capture = capture;
        _settings = settings;
    }

    /// <summary>
    /// Liest den gespeicherten Bildausschnitt neu ein (nach "Bereich festlegen/entfernen" im Tray-Menü).
    /// Wirkt sofort, auch während das Streaming läuft.
    /// </summary>
    public void RefreshRoi() => _roi = ResolveRoi();

    public async Task StartAsync(bool writeFiles, bool serveRtsp, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
            return;

        if (_settings.Profiles.Count == 0)
            throw new InvalidOperationException("Es sind keine Stream-Profile konfiguriert.");

        RefreshRoi();

        var plan = BuildPlan();

        FfmpegRuntime.EnsureInitialized(_settings.FfmpegDirectory);

        // Bedarfsbetrieb: Encoder und Aufnahme laufen nur, solange jemand per RTSP zuschaut.
        // Ohne RTSP (reine Datei-Ausgabe zum Debuggen) oder bei StreamOnDemand=false laufen sie immer.
        var onDemand = serveRtsp && _settings.StreamOnDemand;

        // Mehrere x264-Encoder teilen sich die vCPUs: nicht jeder soll "alle Kerne" belegen.
        var threads = _settings.EncoderThreads > 0
            ? _settings.EncoderThreads
            : Math.Clamp(Environment.ProcessorCount / plan.Count, 1, 4);

        try
        {
            var roiEncoders = new List<IFfmpegEncoder>();

            foreach (var entry in plan)
            {
                var profile = entry.Profile;

                var encoder = new FfmpegH264Encoder(profile, threads)
                {
                    IsActive = !onDemand
                };
                _encoders.Add(encoder);

                if (entry.Source == null)
                {
                    roiEncoders.Add(encoder);
                }
                else
                {
                    var group = _groups.FirstOrDefault(g => g.Source.Key == entry.Source.Key);

                    if (group == null)
                    {
                        GdiDesktopCapture capture;

                        if (entry.Source.Configure == null)
                        {
                            capture = _capture;
                        }
                        else
                        {
                            capture = new GdiDesktopCapture();
                            entry.Source.Configure(capture);
                        }

                        group = new CaptureGroup(entry.Source, capture, entry.Source.Configure != null, () => _roi);
                        _groups.Add(group);
                    }

                    group.ViewList.Add(new View(encoder, isRoi: false));
                }

                Log.Info($"[{profile.Name}] {profile.Path} <- {entry.Description}");

                if (writeFiles)
                {
                    var sink = new H264FileSink(encoder, _settings.StreamOutputDirectory);
                    _fileSinks.Add(sink);
                    Log.Info($"[{profile.Name}] Ausgabe: {sink.FilePath}");
                }

                await encoder.StartAsync(cancellationToken);
            }

            // Der ROI kann auf jedem Bildschirm liegen (auch später per Tray verschoben): Der ROI-Encoder hängt an
            // allen Aufnahmen und nimmt Bilder nur von der, deren Bildschirm gerade der ROI-Bildschirm ist.
            foreach (var group in _groups)
            {
                foreach (var encoder in roiEncoders)
                    group.ViewList.Add(new View(encoder, isRoi: true));

                group.Publish();
            }

            _snapshot = _encoders.ToArray();

            await StartAudioAsync();

            foreach (var group in _groups)
            {
                var capture = group.Capture;

                capture.Label = group.Source.Description;
                capture.FrameReady += group.OnFrame;
                capture.DemandProvider = group.GetDemandedFps;
                capture.DetectUnchangedFrames = _settings.SkipUnchangedFrames;
                capture.IdleFps = _settings.IdleFps;
                capture.CaptureMethod = _settings.CaptureMethod;

                // Höchste Rate unter allen Encodern dieser Aufnahme (ROI-Encoder zählen überall mit: Er kann hierher wandern).
                var captureFps = Math.Clamp(group.ViewList.Max(v => v.Encoder.TargetFps), 1, 60);

                // Läuft die Aufnahme schon (z. B. mit 15 fps), neu starten, damit die höchste Profil-Rate gilt.
                await capture.StopAsync();
                await capture.StartAsync(captureFps);
            }

            if (serveRtsp)
            {
                // Erst jetzt starten, damit der Port erst offen ist, wenn die Encoder liefern.
                _rtsp = new RtspServer(_settings, _snapshot, _aacEncoder);
                await _rtsp.StartAsync(cancellationToken);
            }

            IsRunning = true;
            Log.Info($"Pipeline gestartet: {_encoders.Count} Encoder à {threads} Thread(s), {_groups.Count} Aufnahme(n), " +
                     $"{(onDemand ? "Encoder starten erst bei Abruf" : "dauerhaft")}, " +
                     $"Ruhemodus {(_settings.SkipUnchangedFrames && _settings.IdleFps > 0 ? _settings.IdleFps + " fps" : "aus")}.");
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        // Zuerst RTSP schließen (beendet die Client-Sessions), dann Capture und Encoder.
        if (_rtsp != null)
        {
            await _rtsp.DisposeAsync();
            _rtsp = null;
        }

        foreach (var group in _groups)
        {
            group.Capture.FrameReady -= group.OnFrame;
            group.Capture.DemandProvider = null;
            await group.Capture.StopAsync();

            group.ReleaseViews();

            if (group.OwnsCapture)
                group.Capture.Dispose();
        }

        _groups.Clear();

        await StopAudioAsync();

        _snapshot = Array.Empty<IFfmpegEncoder>();

        foreach (var encoder in _encoders)
            await encoder.DisposeAsync();

        // Erst nach den Encodern schließen, damit deren letzte (Flush-)Pakete noch geschrieben werden.
        foreach (var sink in _fileSinks)
            sink.Dispose();

        _encoders.Clear();
        _fileSinks.Clear();

        if (IsRunning)
            Log.Info("Pipeline gestoppt.");

        IsRunning = false;
    }

    // ------------------------------------------------------------------
    // Streams / Quellen
    // ------------------------------------------------------------------

    private List<PlanEntry> BuildPlan()
    {
        var plan = _settings.AutoStreams ? BuildAutoPlan() : BuildManualPlan();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in plan)
        {
            var path = "/" + entry.Profile.Path.Trim().Trim('/');

            if (!paths.Add(path))
            {
                throw new InvalidOperationException(
                    $"Der Pfad '{path}' kommt mehrfach vor (zuletzt bei '{entry.Profile.Name}'). Jeder Stream braucht einen eigenen Pfad.");
            }
        }

        return plan;
    }

    /// <summary>/desktopN je Bildschirm (N = Nummer aus "\\.\DISPLAYN") plus /roi; Encoder-Parameter vom ersten Profil.</summary>
    private List<PlanEntry> BuildAutoPlan()
    {
        var screens = NumberedScreens();

        if (screens.Count == 0)
            throw new InvalidOperationException("Es wurde kein Bildschirm gefunden.");

        var template = _settings.Profiles[0];

        if (_settings.Profiles.Count > 1)
        {
            Log.Info($"Automatische Streams: Nur das erste Profil ('{template.Name}') dient als Vorlage, " +
                     "die übrigen Profile werden ignoriert (AutoStreams=false schaltet auf manuelle Profile um).");
        }

        var prefix = "/" + template.Path.Trim().Trim('/');

        if (prefix == "/")
            prefix = "/desktop";

        var plan = new List<PlanEntry>();

        foreach (var (screen, number) in screens)
        {
            var source = DisplaySource(screen);
            plan.Add(new PlanEntry(CloneProfile(template, $"Desktop{number}", $"{prefix}{number}"), source, source.Description));
        }

        plan.Add(new PlanEntry(CloneProfile(template, "ROI", RoiPath), null, DescribeRoi(_roi)));

        return plan;
    }

    private List<PlanEntry> BuildManualPlan()
    {
        var plan = new List<PlanEntry>();

        foreach (var profile in _settings.Profiles)
        {
            if (!TryResolveSource(profile.Source, out var source, out var problem))
            {
                Log.Warning($"[{profile.Name}] {profile.Path} wird übersprungen: {problem}");
                continue;
            }

            plan.Add(new PlanEntry(profile, source, source!.Description));
        }

        if (plan.Count == 0)
        {
            throw new InvalidOperationException(
                "Kein Stream-Profil hat eine verfügbare Bildquelle. Vorhandene Bildschirme: " +
                string.Join(", ", Screen.AllScreens.Select(s => s.DeviceName)) + ".");
        }

        return plan;
    }

    private static StreamProfile CloneProfile(StreamProfile p, string name, string path) => new()
    {
        Name = name,
        Path = path,
        Source = "auto",
        Width = p.Width,
        Height = p.Height,
        Fps = p.Fps,
        Bitrate = p.Bitrate,
        H264Profile = p.H264Profile,
        Preset = p.Preset,
        KeyFrameIntervalSeconds = p.KeyFrameIntervalSeconds,
        Encoder = p.Encoder
    };

    /// <summary>Bildschirme sortiert nach ihrer Windows-Nummer (\\.\DISPLAY2 = 2); ohne erkennbare Nummer: Position in der Liste.</summary>
    private static List<(Screen Screen, int Number)> NumberedScreens()
    {
        return Screen.AllScreens
            .Select((screen, index) =>
            {
                var match = Regex.Match(screen.DeviceName, @"DISPLAY(\d+)$", RegexOptions.IgnoreCase);
                return (screen, number: match.Success ? int.Parse(match.Groups[1].Value) : index + 1);
            })
            .OrderBy(x => x.number)
            .ToList();
    }

    /// <summary>Der ROI: der gespeicherte Bildausschnitt, sonst der erste Bildschirm komplett.</summary>
    private RoiTarget ResolveRoi()
    {
        var region = _settings.Region;
        var screens = NumberedScreens();

        if (region != null)
        {
            var screen = screens
                .Select(s => s.Screen)
                .FirstOrDefault(s => string.Equals(s.DeviceName, region.DisplayDeviceName, StringComparison.OrdinalIgnoreCase));

            if (screen != null)
                return new RoiTarget(screen.DeviceName, new Rectangle(region.X, region.Y, region.Width, region.Height));

            Log.Warning($"ROI: Bildschirm '{region.DisplayDeviceName}' ist nicht vorhanden – /roi zeigt den ersten Bildschirm komplett.");
        }

        return new RoiTarget(screens.Count > 0 ? screens[0].Screen.DeviceName : "", null);
    }

    private static string DescribeRoi(RoiTarget roi) => roi.Rect is { } r
        ? $"ROI {r.Width}x{r.Height} ab ({r.X},{r.Y}) auf {ShortName(roi.Device)}"
        : $"ROI = {ShortName(roi.Device)} komplett";

    private static SourceSpec DisplaySource(Screen screen)
    {
        var device = screen.DeviceName;

        return new SourceSpec(
            $"display:{device}",
            $"{ShortName(device)} ({screen.Bounds.Width}x{screen.Bounds.Height})",
            capture => capture.SelectDisplay(device),
            device);
    }

    /// <summary>
    /// Nur manueller Betrieb. "selection"/leer = Tray-Auswahl, "region" = gespeicherter Bildausschnitt, "primary" = Hauptbildschirm,
    /// sonst ein Bildschirm: Gerätename ("\\.\DISPLAY2"), "DISPLAY2" oder nur die Nummer ("2").
    /// </summary>
    private bool TryResolveSource(string? source, out SourceSpec? spec, out string? problem)
    {
        spec = null;
        problem = null;

        var text = (source ?? "").Trim();

        if (text.Length == 0 ||
            text.Equals("selection", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("auswahl", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            spec = new SourceSpec("selection", "Tray-Auswahl", null);
            return true;
        }

        var screens = Screen.AllScreens;

        if (text.Equals("region", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("bereich", StringComparison.OrdinalIgnoreCase))
        {
            var region = _settings.Region;

            if (region == null)
            {
                problem = "Source \"region\", aber es ist kein Bildausschnitt gespeichert (Tray: Bereich festlegen).";
                return false;
            }

            var screen = screens.FirstOrDefault(s => string.Equals(s.DeviceName, region.DisplayDeviceName, StringComparison.OrdinalIgnoreCase));

            if (screen == null)
            {
                problem = $"Der Bildschirm '{region.DisplayDeviceName}' des gespeicherten Bildausschnitts ist nicht vorhanden.";
                return false;
            }

            var rect = new Rectangle(region.X, region.Y, region.Width, region.Height);
            var deviceName = screen.DeviceName;

            spec = new SourceSpec(
                $"region:{deviceName}:{rect.X},{rect.Y},{rect.Width},{rect.Height}",
                $"Bereich {rect.Width}x{rect.Height} auf {ShortName(deviceName)}",
                capture => capture.SetRegion(deviceName, rect),
                deviceName);

            return true;
        }

        Screen? match;

        if (text.Equals("primary", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("haupt", StringComparison.OrdinalIgnoreCase))
        {
            match = Screen.PrimaryScreen ?? screens.FirstOrDefault();
        }
        else
        {
            var wanted = int.TryParse(text, out var number) ? $"DISPLAY{number}" : text.TrimStart('\\', '.');

            match = screens.FirstOrDefault(s =>
                string.Equals(s.DeviceName.TrimStart('\\', '.'), wanted, StringComparison.OrdinalIgnoreCase));
        }

        if (match == null)
        {
            problem = $"Bildschirm '{text}' nicht gefunden. Vorhanden: {string.Join(", ", screens.Select(s => ShortName(s.DeviceName)))}.";
            return false;
        }

        spec = DisplaySource(match);
        return true;
    }

    private static string ShortName(string deviceName) => deviceName.TrimStart('\\', '.');

    // ------------------------------------------------------------------
    // Ton
    // ------------------------------------------------------------------

    /// <summary>Startet Desktop-Ton + AAC-Encoder. Schlägt das fehl (kein Gerät, kein aac-Encoder), läuft die Pipeline ohne Ton weiter.</summary>
    private async Task StartAudioAsync()
    {
        if (!_settings.AudioEnabled)
            return;

        try
        {
            _aacEncoder = new AacEncoder(_settings.AudioBitrate);
            await _aacEncoder.StartAsync();

            _audioCapture = new LoopbackAudioCapture();
            _audioCapture.SamplesAvailable += _aacEncoder.Submit;
            _audioCapture.Start();
        }
        catch (Exception ex)
        {
            Log.Error($"Audio nicht verfügbar, Streams laufen ohne Ton: {ex}");
            await StopAudioAsync();
        }
    }

    private async Task StopAudioAsync()
    {
        _audioCapture?.Dispose();
        _audioCapture = null;

        if (_aacEncoder != null)
        {
            await _aacEncoder.DisposeAsync();
            _aacEncoder = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
