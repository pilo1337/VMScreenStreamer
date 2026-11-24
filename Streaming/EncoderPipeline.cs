using VmScreenStreamer.Audio;
using VmScreenStreamer.Capture;
using VmScreenStreamer.Encoding;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Verbindet das Desktop-Capture mit einem H.264-Encoder je Stream-Profil.
/// Das Capture läuft einmal mit der höchsten Profil-Framerate; jedes aufgenommene Bild wird
/// (referenzgezählt, ohne Kopie) an alle Encoder verteilt. Jeder Encoder arbeitet auf einem
/// eigenen Thread und nimmt nur so viele Bilder, wie sein Profil verlangt.
/// </summary>
public sealed class EncoderPipeline : IAsyncDisposable
{
    private readonly GdiDesktopCapture _capture;
    private readonly StreamerSettings _settings;
    private readonly List<IFfmpegEncoder> _encoders = new();
    private readonly List<H264FileSink> _fileSinks = new();

    private RtspServer? _rtsp;
    private AacEncoder? _aacEncoder;
    private LoopbackAudioCapture? _audioCapture;

    private volatile IFfmpegEncoder[] _snapshot = Array.Empty<IFfmpegEncoder>();

    public bool IsRunning { get; private set; }

    /// <summary>Die laufenden Encoder – hier klinkt sich später der RTSP-Server über PacketReady ein.</summary>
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

    public async Task StartAsync(bool writeFiles, bool serveRtsp, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
            return;

        if (_settings.Profiles.Count == 0)
            throw new InvalidOperationException("Es sind keine Stream-Profile konfiguriert.");

        FfmpegRuntime.EnsureInitialized(_settings.FfmpegDirectory);

        // Bedarfsbetrieb: Encoder und Aufnahme laufen nur, solange jemand per RTSP zuschaut.
        // Ohne RTSP (reine Datei-Ausgabe zum Debuggen) oder bei StreamOnDemand=false laufen sie immer.
        var onDemand = serveRtsp && _settings.StreamOnDemand;

        // Mehrere x264-Encoder teilen sich die vCPUs: nicht jeder soll "alle Kerne" belegen.
        var threads = _settings.EncoderThreads > 0
            ? _settings.EncoderThreads
            : Math.Clamp(Environment.ProcessorCount / _settings.Profiles.Count, 1, 4);

        try
        {
            foreach (var profile in _settings.Profiles)
            {
                var encoder = new FfmpegH264Encoder(profile, threads)
                {
                    IsActive = !onDemand
                };
                _encoders.Add(encoder);

                if (writeFiles)
                {
                    var sink = new H264FileSink(encoder, _settings.StreamOutputDirectory);
                    _fileSinks.Add(sink);
                    Log.Info($"[{profile.Name}] Ausgabe: {sink.FilePath}");
                }

                await encoder.StartAsync(cancellationToken);
            }

            _snapshot = _encoders.ToArray();

            await StartAudioAsync();

            _capture.FrameReady += OnFrame;
            _capture.DemandProvider = GetDemandedFps;
            _capture.DetectUnchangedFrames = _settings.SkipUnchangedFrames;
            _capture.IdleFps = _settings.IdleFps;
            _capture.CaptureMethod = _settings.CaptureMethod;

            var captureFps = Math.Clamp(_settings.Profiles.Max(p => p.Fps), 1, 60);

            // Läuft die Aufnahme schon (z. B. mit 15 fps), neu starten, damit die höchste Profil-Rate gilt.
            await _capture.StopAsync();
            await _capture.StartAsync(captureFps);

            if (serveRtsp)
            {
                // Erst jetzt starten, damit der Port erst offen ist, wenn die Encoder liefern.
                _rtsp = new RtspServer(_settings, _snapshot, _aacEncoder);
                await _rtsp.StartAsync(cancellationToken);
            }

            IsRunning = true;
            Log.Info($"Pipeline gestartet: {_encoders.Count} Encoder à {threads} Thread(s), Capture bis {captureFps} fps, " +
                     $"{(onDemand ? "nur bei Zuschauern" : "dauerhaft")}, " +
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

        _capture.FrameReady -= OnFrame;
        _capture.DemandProvider = null;
        await _capture.StopAsync();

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

    /// <summary>Höchste Bildrate unter den aktiven Encodern; 0 = niemand schaut zu, die Aufnahme pausiert.</summary>
    private int GetDemandedFps()
    {
        var fps = 0;

        foreach (var encoder in _snapshot)
        {
            if (encoder.IsActive && encoder.TargetFps > fps)
                fps = encoder.TargetFps;
        }

        return fps;
    }

    private void OnFrame(SharedFrame frame)
    {
        foreach (var encoder in _snapshot)
        {
            if (encoder.IsActive)
                encoder.Submit(frame);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
