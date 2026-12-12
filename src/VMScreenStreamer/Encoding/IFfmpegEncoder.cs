using VmScreenStreamer.Capture;

namespace VmScreenStreamer.Encoding;

/// <summary>
/// Ein H.264-Encoder für genau ein Stream-Profil. Läuft auf einem eigenen Thread und
/// entkoppelt so die Encoder voneinander und vom Capture.
/// </summary>
public interface IFfmpegEncoder : IAsyncDisposable
{
    string ProfileName { get; }
    string ProfilePath { get; }

    /// <summary>Ziel-Bildrate dieses Profils.</summary>
    int TargetFps { get; }

    /// <summary>
    /// Nur wenn true, bekommt der Encoder Bilder. Bei Bedarfsbetrieb ist er nur aktiv, solange mindestens
    /// ein Client dieses Profil abspielt; sonst ruht er und verbraucht keine CPU.
    /// </summary>
    bool IsActive { get; set; }

    /// <summary>Wird für jedes fertig kodierte H.264-Paket (Annex B) aufgerufen.</summary>
    event Action<H264Packet>? PacketReady;

    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Übergibt ein Bild. Nicht blockierend; der Encoder hält höchstens ein wartendes Bild
    /// (neueres ersetzt älteres). Der Aufrufer behält seine eigene Referenz.
    /// </summary>
    void Submit(SharedFrame frame);

    /// <summary>Erzwingt beim nächsten Bild einen IDR-Keyframe (z. B. wenn ein RTSP-Client einsteigt).</summary>
    void RequestKeyFrame();

    Task StopAsync(CancellationToken cancellationToken);
}
