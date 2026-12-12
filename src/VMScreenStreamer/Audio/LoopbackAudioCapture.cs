using NAudio.CoreAudioApi;
using NAudio.Wave;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Audio;

/// <summary>
/// Greift den Desktop-Ton (alles, was über das Standard-Wiedergabegerät läuft) per WASAPI-Loopback ab
/// und liefert ihn als interleaved Float-Stereo mit 48 kHz. Die Gerätefarmat-Anpassung
/// (Float/16/24 Bit, Mono bis 7.1, andere Samplerate) passiert hier, damit der Encoder immer
/// dasselbe Format bekommt. Wechselt das Standardgerät oder bricht die Aufnahme ab, wird neu gestartet.
/// </summary>
public sealed class LoopbackAudioCapture : IDisposable
{
    private const int TargetRate = 48000;

    private readonly object _sync = new();
    private WasapiLoopbackCapture? _capture;
    private volatile bool _stopping;

    private int _sourceRate;
    private int _channels;
    private int _bitsPerSample;

    // Zustand des linearen Resamplers
    private double _position;
    private float _previousLeft, _previousRight;

    /// <summary>Interleaved Stereo (L, R, L, R, ...), 48 kHz, Float. Wird auf dem WASAPI-Thread aufgerufen.</summary>
    public event Action<float[]>? SamplesAvailable;

    public void Start()
    {
        lock (_sync)
            StartCapture();
    }

    private void StartCapture()
    {
        var capture = new WasapiLoopbackCapture();
        var format = capture.WaveFormat;

        // Im Shared-Mode ist das Mischformat praktisch immer 32 Bit Float; 16/24 Bit PCM werden ebenfalls unterstützt.
        if (format.BitsPerSample != 32 && format.BitsPerSample != 16 && format.BitsPerSample != 24)
        {
            capture.Dispose();
            throw new NotSupportedException($"Nicht unterstütztes Audioformat: {format.BitsPerSample} Bit.");
        }

        _sourceRate = format.SampleRate;
        _channels = format.Channels;
        _bitsPerSample = format.BitsPerSample;
        _position = 0;
        _previousLeft = _previousRight = 0;

        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;
        capture.StartRecording();

        _capture = capture;

        Log.Info($"Audio-Loopback gestartet: {_sourceRate} Hz, {_channels} Kanäle, {_bitsPerSample} Bit -> 48000 Hz Stereo.");
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var handler = SamplesAvailable;

        if (handler == null || e.BytesRecorded <= 0)
            return;

        var bytesPerSample = _bitsPerSample / 8;
        var frameBytes = bytesPerSample * _channels;
        var frames = e.BytesRecorded / frameBytes;

        if (frames == 0)
            return;

        var stereo = new float[frames * 2];

        for (var frame = 0; frame < frames; frame++)
        {
            var baseIndex = frame * frameBytes;
            var (left, right) = Downmix(e.Buffer, baseIndex, bytesPerSample);
            stereo[frame * 2] = left;
            stereo[frame * 2 + 1] = right;
        }

        handler(_sourceRate == TargetRate ? stereo : Resample(stereo, frames));
    }

    /// <summary>Mischt einen Frame beliebiger Kanalzahl auf Stereo (Kanalreihenfolge laut WASAPI: FL FR FC LFE BL BR SL SR).</summary>
    private (float Left, float Right) Downmix(byte[] buffer, int frameIndex, int bytesPerSample)
    {
        float Channel(int c) => ReadSample(buffer, frameIndex + c * bytesPerSample);

        float left, right;

        if (_channels == 1)
        {
            left = right = Channel(0);
        }
        else
        {
            left = Channel(0);
            right = Channel(1);

            if (_channels >= 6)
            {
                var center = Channel(2) * 0.707f;
                left += center + Channel(4) * 0.707f;
                right += center + Channel(5) * 0.707f;

                if (_channels >= 8)
                {
                    left += Channel(6) * 0.707f;
                    right += Channel(7) * 0.707f;
                }
            }
        }

        return (Math.Clamp(left, -1f, 1f), Math.Clamp(right, -1f, 1f));
    }

    private float ReadSample(byte[] buffer, int index)
    {
        switch (_bitsPerSample)
        {
            case 32:
                return BitConverter.ToSingle(buffer, index);
            case 16:
                return BitConverter.ToInt16(buffer, index) / 32768f;
            default: // 24 Bit, little endian, vorzeichenbehaftet
                var value = (buffer[index + 2] << 24) | (buffer[index + 1] << 16) | (buffer[index] << 8);
                return (value >> 8) / 8388608f;
        }
    }

    /// <summary>Lineare Interpolation auf 48 kHz (Zustand bleibt über Blöcke hinweg erhalten).</summary>
    private float[] Resample(float[] source, int frames)
    {
        var step = (double)_sourceRate / TargetRate;
        var output = new float[((int)((frames + 2) / step) + 4) * 2];
        var count = 0;
        var position = _position;

        while (position < frames - 1)
        {
            var index = (int)Math.Floor(position);
            var fraction = (float)(position - index);

            float leftA, rightA;

            if (index < 0)
            {
                leftA = _previousLeft;
                rightA = _previousRight;
            }
            else
            {
                leftA = source[index * 2];
                rightA = source[index * 2 + 1];
            }

            var leftB = source[(index + 1) * 2];
            var rightB = source[(index + 1) * 2 + 1];

            output[count++] = leftA + (leftB - leftA) * fraction;
            output[count++] = rightA + (rightB - rightA) * fraction;

            position += step;
        }

        _position = position - frames;
        _previousLeft = source[(frames - 1) * 2];
        _previousRight = source[(frames - 1) * 2 + 1];

        Array.Resize(ref output, count);
        return output;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping)
            return;

        if (e.Exception != null)
            Log.Warning($"Audio-Loopback unterbrochen: {e.Exception.Message}");
        else
            Log.Warning("Audio-Loopback gestoppt (z. B. Gerätewechsel) – starte neu.");

        _ = Task.Run(RestartLoopAsync);
    }

    private async Task RestartLoopAsync()
    {
        while (!_stopping)
        {
            await Task.Delay(1000);

            lock (_sync)
            {
                if (_stopping)
                    return;

                DisposeCapture();

                try
                {
                    StartCapture();
                    return;
                }
                catch (Exception ex)
                {
                    Log.Warning($"Audio-Neustart fehlgeschlagen: {ex.Message}");
                }
            }
        }
    }

    private void DisposeCapture()
    {
        var capture = _capture;
        _capture = null;

        if (capture == null)
            return;

        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;

        try
        {
            capture.StopRecording();
        }
        catch
        {
            // Bereits gestoppt.
        }

        capture.Dispose();
    }

    public void Dispose()
    {
        _stopping = true;

        lock (_sync)
            DisposeCapture();
    }
}
