using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using FFmpeg.AutoGen;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Encoding;

/// <summary>Ein AAC-Frame. <see cref="Timestamp"/> in Samples bei 48 kHz, <see cref="CaptureTicks"/> der zugehörige Zeitpunkt auf der Stopwatch-Uhr.</summary>
public readonly record struct AacPacket(byte[] Data, long Timestamp, long CaptureTicks);

/// <summary>
/// AAC-LC-Encoder (FFmpeg "aac"), 48 kHz Stereo. Nimmt interleaved Float-Stereo entgegen.
/// WASAPI-Loopback liefert bei Stille keine Daten; der Encoder füllt deshalb anhand der Systemuhr
/// Stille nach, damit der Audiostrom lückenlos weiterläuft und mit dem Video synchron bleibt.
/// </summary>
public sealed class AacEncoder : IAsyncDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    /// <summary>AudioSpecificConfig für AAC-LC, 48 kHz, Stereo (Objekttyp 2, Frequenzindex 3, Kanäle 2).</summary>
    public static readonly byte[] AudioSpecificConfig = { 0x11, 0x90 };

    private readonly int _bitrate;

    private readonly Channel<float[]> _inbox = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private CancellationTokenSource? _cts;
    private Task? _worker;

    // Nur vom Worker-Thread genutzt:
    private unsafe AVCodecContext* _ctx;
    private unsafe AVFrame* _frame;
    private unsafe AVPacket* _packet;
    private int _frameSize;
    private float[] _pcm = new float[4096 * Channels];
    private int _pcmCount; // Anzahl float-Werte im Puffer
    private long _timeline; // Zeitstempel des nächsten Frames in Samples
    private long _lastPacketTimestamp = -1024;
    private long _clockStartTicks; // Stopwatch-Zeitpunkt, an dem die Audio-Zeitleiste bei 0 beginnt

    public event Action<AacPacket>? PacketReady;

    public AacEncoder(int bitrate)
    {
        _bitrate = bitrate;
    }

    public Task StartAsync()
    {
        if (_worker != null)
            return Task.CompletedTask;

        OpenCodec(); // Fehler (z. B. kein "aac"-Encoder in der FFmpeg-Build) sofort beim Start melden

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _worker = Task.Factory.StartNew(
            () => RunAsync(token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        Log.Info($"AAC-Encoder gestartet: {SampleRate} Hz, Stereo, {_bitrate / 1000} kbit/s.");
        return Task.CompletedTask;
    }

    /// <summary>Interleaved Stereo (L, R, ...), Float, 48 kHz. Darf von jedem Thread aufgerufen werden.</summary>
    public void Submit(float[] samples) => _inbox.Writer.TryWrite(samples);

    public async Task StopAsync()
    {
        var worker = _worker;

        if (worker == null)
            return;

        _inbox.Writer.TryComplete();
        _cts?.Cancel();

        try
        {
            await worker;
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }

        _worker = null;
        _cts?.Dispose();
        _cts = null;
        Log.Info("AAC-Encoder gestoppt.");
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    // ------------------------------------------------------------------

    private async Task RunAsync(CancellationToken token)
    {
        _clockStartTicks = Stopwatch.GetTimestamp();
        var clock = Stopwatch.StartNew();
        long queuedFrames = 0; // bisher eingespeiste Sample-Frames inkl. Stille

        try
        {
            while (!token.IsCancellationRequested)
            {
                while (_inbox.Reader.TryRead(out var chunk))
                {
                    Append(chunk, chunk.Length);
                    queuedFrames += chunk.Length / Channels;
                }

                // Hinkt der Audiostrom der Wanduhr hinterher (nichts spielt), Stille ergänzen.
                var expected = clock.ElapsedMilliseconds * SampleRate / 1000;
                var behind = expected - queuedFrames;

                if (behind > 2 * _frameSize)
                {
                    var fill = behind - _frameSize;

                    if (behind > SampleRate)
                    {
                        // Lange Pause (z. B. Standby): Zeitleiste überspringen statt Minuten an Stille zu kodieren.
                        _timeline += fill;
                    }
                    else
                    {
                        AppendSilence((int)fill);
                    }

                    queuedFrames += fill;
                }

                while (_pcmCount >= _frameSize * Channels)
                    EncodeFrame();

                await Task.Delay(5, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }
        catch (Exception ex)
        {
            Log.Error($"AAC-Encoder-Fehler, Audio wird beendet: {ex}");
        }
        finally
        {
            try
            {
                CloseCodec();
            }
            catch (Exception ex)
            {
                Log.Error($"AAC-Encoder beim Schließen: {ex.Message}");
            }
        }
    }

    private void Append(float[] data, int count)
    {
        EnsureCapacity(_pcmCount + count);
        Array.Copy(data, 0, _pcm, _pcmCount, count);
        _pcmCount += count;
    }

    private void AppendSilence(int frames)
    {
        var count = frames * Channels;
        EnsureCapacity(_pcmCount + count);
        Array.Clear(_pcm, _pcmCount, count);
        _pcmCount += count;
    }

    private void EnsureCapacity(int needed)
    {
        if (_pcm.Length < needed)
            Array.Resize(ref _pcm, Math.Max(needed, _pcm.Length * 2));
    }

    private unsafe void EncodeFrame()
    {
        Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");

        // Interleaved -> planar (FLTP)
        var left = (float*)_frame->data[0];
        var right = (float*)_frame->data[1];

        for (var i = 0; i < _frameSize; i++)
        {
            left[i] = _pcm[i * 2];
            right[i] = _pcm[i * 2 + 1];
        }

        var consumed = _frameSize * Channels;
        Array.Copy(_pcm, consumed, _pcm, 0, _pcmCount - consumed);
        _pcmCount -= consumed;

        _frame->pts = _timeline;
        _timeline += _frameSize;

        Check(ffmpeg.avcodec_send_frame(_ctx, _frame), "avcodec_send_frame(aac)");
        DrainPackets();
    }

    private unsafe void DrainPackets()
    {
        while (true)
        {
            var result = ffmpeg.avcodec_receive_packet(_ctx, _packet);

            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF)
                return;

            Check(result, "avcodec_receive_packet(aac)");

            try
            {
                var size = _packet->size;

                if (size <= 0)
                    continue;

                var data = new byte[size];
                Marshal.Copy((IntPtr)_packet->data, data, 0, size);

                // pts des AAC-Encoders ist die Präsentationszeit des Pakets inklusive Priming (das erste Paket
                // hat -1024). Genau diesen Wert übernehmen, dann liegt der Ton exakt auf der Zeitleiste.
                var timestamp = _packet->pts == ffmpeg.AV_NOPTS_VALUE
                    ? _lastPacketTimestamp + _frameSize
                    : _packet->pts;

                _lastPacketTimestamp = timestamp;

                var captureTicks = _clockStartTicks + (long)(timestamp * (double)Stopwatch.Frequency / SampleRate);

                try
                {
                    PacketReady?.Invoke(new AacPacket(data, timestamp, captureTicks));
                }
                catch (Exception ex)
                {
                    Log.Error($"AacEncoder.PacketReady-Handler: {ex.Message}");
                }
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    private unsafe void OpenCodec()
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name("aac");

        if (codec == null)
            throw new InvalidOperationException("Der FFmpeg-Encoder 'aac' ist in dieser FFmpeg-Build nicht enthalten.");

        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        ctx->sample_rate = SampleRate;
        ctx->bit_rate = _bitrate;
        ctx->time_base = new AVRational { num = 1, den = SampleRate };
        ffmpeg.av_channel_layout_default(&ctx->ch_layout, Channels);

        var result = ffmpeg.avcodec_open2(ctx, codec, null);

        if (result < 0)
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw new InvalidOperationException($"avcodec_open2(aac): {ErrorText(result)}");
        }

        _ctx = ctx;
        _frameSize = ctx->frame_size > 0 ? ctx->frame_size : 1024;

        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _frame->sample_rate = SampleRate;
        _frame->nb_samples = _frameSize;
        ffmpeg.av_channel_layout_default(&_frame->ch_layout, Channels);
        Check(ffmpeg.av_frame_get_buffer(_frame, 0), "av_frame_get_buffer(aac)");

        _packet = ffmpeg.av_packet_alloc();
    }

    private unsafe void CloseCodec()
    {
        if (_ctx != null)
        {
            ffmpeg.avcodec_send_frame(_ctx, null); // Flush
            DrainPackets();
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
}
