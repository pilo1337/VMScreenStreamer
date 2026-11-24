using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using FFmpeg.AutoGen;
using VmScreenStreamer.Capture;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;

namespace VmScreenStreamer.Encoding;

/// <summary>
/// H.264-Encoder für ein <see cref="StreamProfile"/>, direkt über die FFmpeg-C-API (FFmpeg.AutoGen).
/// Alle FFmpeg-Aufrufe laufen auf dem Worker-Thread dieses Encoders.
///
/// Ablauf pro Bild: BGRA -> (swscale: skalieren + nach YUV420P) -> libx264/NVENC/QSV/AMF/MF -> Annex-B-Pakete.
/// Der Encoder wird erst mit dem ersten Bild angelegt (Quellgröße ist vorher unbekannt) und bei
/// geänderter Quellgröße (z. B. Monitorwechsel) neu aufgebaut; die Zeitachse läuft dabei weiter.
/// </summary>
public sealed class FfmpegH264Encoder : IFfmpegEncoder
{
    private static readonly string[] AutoCandidates =
        { "libx264", "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf" };

    private readonly StreamProfile _profile;
    private readonly Channel<SharedFrame> _inbox;

    private CancellationTokenSource? _cts;
    private Task? _worker;

    // Nur vom Worker-Thread angefasst:
    private unsafe AVCodecContext* _ctx;
    private unsafe AVFrame* _frame;
    private unsafe AVPacket* _packet;
    private unsafe SwsContext* _sws;
    private int _srcWidth, _srcHeight, _dstWidth, _dstHeight;
    private long _nextPts;
    private readonly Dictionary<long, long> _captureTimes = new(); // Bildnummer -> Aufnahmezeit (Ticks)
    private volatile bool _forceKeyFrame;
    private volatile bool _active = true;
    private long _convertedContentId = -1;   // Inhalt, der gerade im YUV-Bild (_frame) steht
    private long _lastKeyTicks;              // Zeitpunkt des letzten Keyframes
    private readonly int _threads;
    private string _codecName = "";
    private byte[] _packetBuffer = new byte[256 * 1024];

    // Statistik:
    private long _framesEncoded, _framesSkipped, _bytesOut;
    private long _lastStatsTicks;
    private long _lastStatsFrames, _lastStatsBytes;
    private long _statFrames, _statSwsTicks, _statEncodeTicks;
    private long _statPacingSkips, _statReusedConversions, _statInboxDrops; // Diagnose

    public string ProfileName => _profile.Name;
    public string ProfilePath => _profile.Path;
    public int TargetFps => Math.Clamp(_profile.Fps, 1, 60);

    /// <summary>Nur aktive Encoder bekommen Bilder (sonst ruht der Thread, ohne CPU zu verbrauchen).</summary>
    public bool IsActive
    {
        get => _active;
        set => _active = value;
    }

    public event Action<H264Packet>? PacketReady;

    /// <param name="threads">Anzahl Encoder-Threads (libx264 etc.); 0 = Standard des Encoders.</param>
    public FfmpegH264Encoder(StreamProfile profile, int threads = 0)
    {
        _profile = profile;
        _threads = threads;

        // Genau ein wartendes Bild; ein neues Bild verdrängt das alte (Latest-wins, keine Latenz-Aufstauung).
        _inbox = Channel.CreateBounded<SharedFrame>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            },
            dropped =>
            {
                Interlocked.Increment(ref _statInboxDrops); // Encoder kam nicht hinterher
                dropped.Release();
            });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_worker != null)
            return Task.CompletedTask;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _worker = Task.Factory.StartNew(
            () => RunAsync(token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        Log.Info($"[{_profile.Name}] Encoder gestartet: {_profile.Width}x{_profile.Height} max, " +
                 $"{_profile.Fps} fps, {_profile.Bitrate / 1000} kbit/s, Profil {_profile.H264Profile}.");

        return Task.CompletedTask;
    }

    public void RequestKeyFrame() => _forceKeyFrame = true;

    public void Submit(SharedFrame frame)
    {
        frame.AddRef();

        if (!_inbox.Writer.TryWrite(frame))
            frame.Release(); // Encoder bereits gestoppt.
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var worker = _worker;

        if (worker == null)
            return;

        _inbox.Writer.TryComplete();
        _cts?.Cancel();

        try
        {
            await worker.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }

        _worker = null;
        _cts?.Dispose();
        _cts = null;

        Log.Info($"[{_profile.Name}] Encoder gestoppt. Kodiert: {_framesEncoded} Bilder, " +
                 $"{_bytesOut / 1024} KiB, übersprungen: {_framesSkipped}.");
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    // ------------------------------------------------------------------
    // Worker
    // ------------------------------------------------------------------

    private async Task RunAsync(CancellationToken token)
    {
        var fps = Math.Clamp(_profile.Fps, 1, 60);
        var intervalTicks = Stopwatch.Frequency / fps;
        var nextDue = 0L;
        var first = true;

        try
        {
            await foreach (var frame in _inbox.Reader.ReadAllAsync(token))
            {
                try
                {
                    var now = Stopwatch.GetTimestamp();
                    LogStatsIfDue();

                    // Das Capture läuft mit der höchsten Profil-Framerate; langsamere Profile
                    // nehmen nur jedes n-te Bild (mit 1/4 Intervall Toleranz gegen Jitter).
                    if (!first && now + intervalTicks / 4 < nextDue)
                    {
                        _framesSkipped++;
                        _statPacingSkips++;
                        continue;
                    }

                    nextDue = first || now - nextDue > intervalTicks
                        ? now + intervalTicks
                        : nextDue + intervalTicks;
                    first = false;

                    EncodeFrame(frame);
                }
                finally
                {
                    frame.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }
        catch (Exception ex)
        {
            Log.Error($"[{_profile.Name}] Encoder-Fehler, Encoder wird beendet: {ex}");
        }
        finally
        {
            while (_inbox.Reader.TryRead(out var rest))
                rest.Release();

            try
            {
                CloseCodec(flush: true);
            }
            catch (Exception ex)
            {
                Log.Error($"[{_profile.Name}] Fehler beim Schließen: {ex.Message}");
            }
        }
    }

    private unsafe void EncodeFrame(SharedFrame source)
    {
        if (_ctx == null || source.Width != _srcWidth || source.Height != _srcHeight)
        {
            CloseCodec(flush: true);
            OpenCodec(source.Width, source.Height);
        }

        var swsStart = Stopwatch.GetTimestamp();

        // Gleicher Bildinhalt wie beim letzten Bild (ruhender Desktop): Die Umrechnung nach YUV entfällt, das YUV-Bild
        // wird einfach noch einmal kodiert. Das Bild selbst wird trotzdem kodiert, der Datenstrom behält so seinen
        // gleichmäßigen Takt (Player vertragen Lücken im Videostrom schlecht). Die Inhalts-Nummer (statt eines
        // "verändert"-Flags) ist robust gegen verworfene oder übersprungene Bilder.
        var convert = source.ContentId != _convertedContentId;

        if (convert)
            Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");
        else
            _statReusedConversions++;

        if (convert)
        fixed (byte* src = source.Buffer)
        {
            var srcData = new byte*[] { src, null, null, null };
            var srcStride = new[] { source.Stride, 0, 0, 0 };

            var scaled = ffmpeg.sws_scale(
                _sws,
                srcData,
                srcStride,
                0,
                source.Height,
                _frame->data,
                _frame->linesize);

            if (scaled <= 0)
                throw new InvalidOperationException("sws_scale lieferte keine Zeilen.");

            _convertedContentId = source.ContentId;
        }

        var encodeStart = Stopwatch.GetTimestamp();
        _statSwsTicks += encodeStart - swsStart;

        // Aufnahmezeit des Bildes merken; das Paket kommt mit derselben pts zurück (keine B-Frames).
        if (_captureTimes.Count > 256)
            _captureTimes.Clear();

        _captureTimes[_nextPts] = source.TimestampTicks;
        _frame->pts = _nextPts++;

        // Keyframe erzwingen: auf Anforderung (neuer RTSP-Client) und spätestens nach KeyFrameIntervalSeconds
        // Wanduhrzeit. x264 zählt sein Intervall in Bildern; bei ruhendem Bildschirm (wenige Bilder pro Sekunde)
        // wäre die Wartezeit auf den nächsten Keyframe sonst ein Vielfaches länger, und ein Client nach
        // Paketverlust sähe entsprechend lange ein Standbild.
        var now = Stopwatch.GetTimestamp();
        var keyInterval = Stopwatch.Frequency * Math.Max(1, _profile.KeyFrameIntervalSeconds);
        var forceKey = _forceKeyFrame || now - _lastKeyTicks >= keyInterval;

        _frame->pict_type = forceKey
            ? AVPictureType.AV_PICTURE_TYPE_I
            : AVPictureType.AV_PICTURE_TYPE_NONE;
        _forceKeyFrame = false;

        Check(ffmpeg.avcodec_send_frame(_ctx, _frame), "avcodec_send_frame");
        DrainPackets();

        _statEncodeTicks += Stopwatch.GetTimestamp() - encodeStart;
        _statFrames++;
    }

    private unsafe void DrainPackets()
    {
        while (true)
        {
            var result = ffmpeg.avcodec_receive_packet(_ctx, _packet);

            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF)
                return;

            Check(result, "avcodec_receive_packet");

            try
            {
                EmitPacket(_packet);
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    private unsafe void EmitPacket(AVPacket* packet)
    {
        var size = packet->size;

        if (size <= 0)
            return;

        if (_packetBuffer.Length < size)
            _packetBuffer = new byte[Math.Max(size, _packetBuffer.Length * 2)];

        Marshal.Copy((IntPtr)packet->data, _packetBuffer, 0, size);

        _framesEncoded++;
        _bytesOut += size;

        if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
            _lastKeyTicks = Stopwatch.GetTimestamp();

        var ptsMs = ffmpeg.av_rescale_q(
            packet->pts,
            _ctx->time_base,
            new AVRational { num = 1, den = 1000 });

        var captureTicks = _captureTimes.Remove(packet->pts, out var captured)
            ? captured
            : Stopwatch.GetTimestamp();

        var handler = PacketReady;

        if (handler == null)
            return;

        try
        {
            handler(new H264Packet(
                _profile.Name,
                _profile.Path,
                new ReadOnlyMemory<byte>(_packetBuffer, 0, size),
                (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0,
                ptsMs,
                captureTicks));
        }
        catch (Exception ex)
        {
            Log.Error($"[{_profile.Name}] PacketReady-Handler: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Codec-Lebenszyklus
    // ------------------------------------------------------------------

    private unsafe void OpenCodec(int srcWidth, int srcHeight)
    {
        _srcWidth = srcWidth;
        _srcHeight = srcHeight;
        (_dstWidth, _dstHeight) = FitSize(srcWidth, srcHeight, _profile.Width, _profile.Height);

        var useAuto = string.IsNullOrWhiteSpace(_profile.Encoder)
            || string.Equals(_profile.Encoder, "auto", StringComparison.OrdinalIgnoreCase);

        string[] candidates = useAuto ? AutoCandidates : new[] { _profile.Encoder };

        foreach (var name in candidates)
        {
            var codec = ffmpeg.avcodec_find_encoder_by_name(name);

            if (codec == null)
                continue;

            var ctx = ffmpeg.avcodec_alloc_context3(codec);
            ConfigureContext(ctx, name);

            var result = ffmpeg.avcodec_open2(ctx, codec, null);

            if (result < 0)
            {
                Log.Warning($"[{_profile.Name}] Encoder '{name}' nicht nutzbar: {ErrorText(result)}");
                ffmpeg.avcodec_free_context(&ctx);
                continue;
            }

            _ctx = ctx;
            _codecName = name;
            break;
        }

        if (_ctx == null)
        {
            throw new InvalidOperationException(
                "Kein H.264-Encoder verfügbar (versucht: " + string.Join(", ", candidates) + "). " +
                "Die FFmpeg-Build muss libx264 oder einen Hardware-Encoder (nvenc/qsv/amf/mf) enthalten.");
        }

        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        _frame->width = _dstWidth;
        _frame->height = _dstHeight;
        Check(ffmpeg.av_frame_get_buffer(_frame, 32), "av_frame_get_buffer");

        _packet = ffmpeg.av_packet_alloc();
        _convertedContentId = -1; // neues YUV-Bild: noch ohne Inhalt

        _sws = ffmpeg.sws_getContext(
            _srcWidth, _srcHeight, AVPixelFormat.AV_PIX_FMT_BGRA,
            _dstWidth, _dstHeight, AVPixelFormat.AV_PIX_FMT_YUV420P,
            (int)SwsFlags.SWS_BILINEAR, null, null, null);

        if (_sws == null)
            throw new InvalidOperationException("sws_getContext fehlgeschlagen.");

        Log.Info($"[{_profile.Name}] {_codecName}: {_srcWidth}x{_srcHeight} -> {_dstWidth}x{_dstHeight}, " +
                 $"{_profile.H264Profile}, {_profile.Fps} fps, {_profile.Bitrate / 1000} kbit/s.");
    }

    private unsafe void ConfigureContext(AVCodecContext* ctx, string codecName)
    {
        var fps = Math.Clamp(_profile.Fps, 1, 60);

        ctx->width = _dstWidth;
        ctx->height = _dstHeight;
        ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
        ctx->time_base = new AVRational { num = 1, den = fps };
        ctx->framerate = new AVRational { num = fps, den = 1 };

        ctx->bit_rate = _profile.Bitrate;
        ctx->rc_max_rate = _profile.Bitrate;
        ctx->rc_buffer_size = _profile.Bitrate; // ca. 1 s Puffer

        // Mehrere Encoder parallel: Jeder mit eigener, kleiner Thread-Zahl. Das Standardverhalten (mehr Threads als Kerne
        // pro Encoder) kostet in VMs viel CPU durch Kontextwechsel und Spin-Waits.
        if (_threads > 0)
            ctx->thread_count = _threads;

        ctx->gop_size = fps * Math.Max(1, _profile.KeyFrameIntervalSeconds);
        ctx->max_b_frames = 0; // niedrige Latenz, außerdem Pflicht für Baseline

        // swscale konvertiert standardmäßig nach BT.601 / limited range -> im Stream entsprechend kennzeichnen,
        // sonst interpretieren Player HD-Streams als BT.709 und die Farben verschieben sich leicht.
        ctx->colorspace = AVColorSpace.AVCOL_SPC_SMPTE170M;
        ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_SMPTE170M;
        ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_SMPTE170M;
        ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;

        // Bewusst KEIN AV_CODEC_FLAG_GLOBAL_HEADER: SPS/PPS bleiben vor jedem Keyframe im Strom (Annex B),
        // so kann ein später zugeschalteter RTSP-Client jederzeit einsteigen.

        SetOption(ctx, "profile", _profile.H264Profile);

        switch (codecName)
        {
            case "libx264":
                SetOption(ctx, "preset", _profile.Preset);
                SetOption(ctx, "tune", "zerolatency");
                SetOption(ctx, "forced-idr", "1"); // erzwungene I-Frames als echte IDR (Einstiegspunkt)
                break;
            case "h264_nvenc":
                SetOption(ctx, "preset", "p4");
                SetOption(ctx, "tune", "ll");
                SetOption(ctx, "zerolatency", "1");
                SetOption(ctx, "forced-idr", "1");
                break;
            case "h264_qsv":
                SetOption(ctx, "preset", "veryfast");
                break;
            case "h264_amf":
                SetOption(ctx, "usage", "lowlatency");
                break;
        }
    }

    private unsafe void SetOption(AVCodecContext* ctx, string name, string value)
    {
        var result = ffmpeg.av_opt_set(ctx->priv_data, name, value, 0);

        if (result < 0)
            Log.Debug($"[{_profile.Name}] Option {name}={value} wird von diesem Encoder nicht unterstützt (ignoriert).");
    }

    private unsafe void CloseCodec(bool flush)
    {
        if (flush && _ctx != null)
        {
            ffmpeg.avcodec_send_frame(_ctx, null); // Flush-Signal
            DrainPackets();
        }

        if (_sws != null)
        {
            ffmpeg.sws_freeContext(_sws);
            _sws = null;
        }

        if (_frame != null)
        {
            var frame = _frame;
            ffmpeg.av_frame_free(&frame);
            _frame = null;
        }

        if (_packet != null)
        {
            var packet = _packet;
            ffmpeg.av_packet_free(&packet);
            _packet = null;
        }

        if (_ctx != null)
        {
            var ctx = _ctx;
            ffmpeg.avcodec_free_context(&ctx);
            _ctx = null;
        }
    }

    // ------------------------------------------------------------------
    // Hilfsfunktionen
    // ------------------------------------------------------------------

    /// <summary>
    /// Größte Ausgabegröße innerhalb des Profil-Rahmens, Seitenverhältnis bleibt erhalten,
    /// kein Hochskalieren, Breite/Höhe gerade (Voraussetzung für YUV420).
    /// </summary>
    private static (int Width, int Height) FitSize(int srcWidth, int srcHeight, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / srcWidth, (double)maxHeight / srcHeight));

        var width = Math.Max(2, (int)Math.Round(srcWidth * scale) & ~1);
        var height = Math.Max(2, (int)Math.Round(srcHeight * scale) & ~1);

        return (width, height);
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException($"{operation}: {ErrorText(result)}");
    }

    private static unsafe string ErrorText(int error)
    {
        const int size = 256;
        var buffer = stackalloc byte[size];
        ffmpeg.av_strerror(error, buffer, size);
        return $"{Marshal.PtrToStringAnsi((IntPtr)buffer)} ({error})";
    }

    private void LogStatsIfDue()
    {
        var now = Stopwatch.GetTimestamp();

        if (_lastStatsTicks == 0)
        {
            _lastStatsTicks = now;
            return;
        }

        var elapsed = (now - _lastStatsTicks) / (double)Stopwatch.Frequency;

        if (elapsed < 10)
            return;

        var fps = (_framesEncoded - _lastStatsFrames) / elapsed;
        var kbps = (_bytesOut - _lastStatsBytes) * 8 / 1000.0 / elapsed;

        var ticksPerMs = Stopwatch.Frequency / 1000.0;
        var swsMs = _statFrames > 0 ? _statSwsTicks / ticksPerMs / _statFrames : 0;
        var encodeMs = _statFrames > 0 ? _statEncodeTicks / ticksPerMs / _statFrames : 0;

        Log.Debug($"[{_profile.Name}] {fps:F1} fps, {kbps:F0} kbit/s (Ziel {_profile.Fps} fps, " +
                 $"{_profile.Bitrate / 1000} kbit/s); Skalieren {swsMs:F1} ms, Kodieren {encodeMs:F1} ms pro Bild, " +
                 $"{_codecName}; übersprungen (Takt): {_statPacingSkips}, Umrechnung gespart: {_statReusedConversions}; " +
                 $"verdrängt (Encoder zu langsam): {Interlocked.Exchange(ref _statInboxDrops, 0)}");

        _statFrames = _statSwsTicks = _statEncodeTicks = 0;
        _statPacingSkips = _statReusedConversions = 0;

        _lastStatsTicks = now;
        _lastStatsFrames = _framesEncoded;
        _lastStatsBytes = _bytesOut;
    }
}
