namespace VmScreenStreamer.Encoding;

/// <summary>
/// Schreibt die Pakete eines Encoders als rohen H.264-Elementarstrom (Annex B) in eine Datei.
/// Abspielbar z. B. mit "ffplay datei.h264" oder VLC. Dient zur Validierung der Encoder,
/// bevor ein RTSP-Server angeschlossen wird.
/// </summary>
public sealed class H264FileSink : IDisposable
{
    private readonly IFfmpegEncoder _encoder;
    private readonly FileStream _stream;
    private readonly object _lock = new();
    private bool _disposed;

    public string FilePath { get; }

    public H264FileSink(IFfmpegEncoder encoder, string directory)
    {
        _encoder = encoder;

        Directory.CreateDirectory(directory);

        var safeName = string.Concat(
            encoder.ProfileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

        FilePath = Path.Combine(directory, $"{safeName}-{DateTime.Now:yyyyMMdd-HHmmss}.h264");

        _stream = new FileStream(
            FilePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);

        _encoder.PacketReady += OnPacket;
    }

private void OnPacket(H264Packet packet)
{
    lock (_lock)
    {
        if (_disposed)
            return;

        _stream.Write(packet.Data.Span);
        _stream.Flush(); // sofort auf die Platte, damit man beim Debuggen den Fortschritt sieht
    }
}

    public void Dispose()
    {
        _encoder.PacketReady -= OnPacket;

        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _stream.Flush();
            _stream.Dispose();
        }
    }
}
