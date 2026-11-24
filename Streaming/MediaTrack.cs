using System.Buffers.Binary;
using System.Text;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Eine Medieneinheit, die an RTP-Clients geht: bei Video eine H.264-Access-Unit (mit NAL-Liste),
/// bei Audio ein AAC-Frame. <see cref="RtpTimestamp"/> ist bereits in der Taktrate des Tracks
/// (Video 90 kHz, Audio 48 kHz) und beginnt beim jeweiligen Encoder bei 0.
/// </summary>
internal sealed record AccessUnit(
    byte[] Data,
    (int Offset, int Length)[] Nals,
    long RtpTimestamp,
    bool IsKeyFrame);

/// <summary>Zerlegt eine <see cref="AccessUnit"/> in RTP-Pakete. Eine Instanz pro Client und Track.</summary>
internal interface IRtpPacketizer
{
    /// <summary>RTP-Paket beginnt bei Index 4; davor ist Platz für den Interleaved-Header ($, Kanal, Länge).</summary>
    byte[] Buffer { get; }

    uint Ssrc { get; }

    /// <summary>Liefert pro RTP-Paket dessen Länge. Der Puffer ist nur bis zum nächsten MoveNext gültig.</summary>
    IEnumerable<int> Packetize(AccessUnit unit, uint timestamp);
}

internal static class RtpHeader
{
    public const int Offset = 4;
    public const int Size = 12;

    public static void Write(byte[] buffer, int payloadType, bool marker, ushort sequence, uint timestamp, uint ssrc)
    {
        buffer[Offset + 0] = 0x80; // Version 2, kein Padding/Extension/CSRC
        buffer[Offset + 1] = (byte)((marker ? 0x80 : 0) | payloadType);
        BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(buffer, Offset + 2, 2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(buffer, Offset + 4, 4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(buffer, Offset + 8, 4), ssrc);
    }
}

/// <summary>Ein RTSP-Track (Video oder Audio), gespeist von einem Encoder, mit den Sessions der spielenden Clients.</summary>
internal abstract class MediaTrack : IDisposable
{
    private readonly object _lock = new();
    private volatile RtspSession[] _sessions = Array.Empty<RtspSession>();

    protected RtspSession[] Sessions => _sessions;

    public abstract int TrackId { get; }

    /// <summary>RTP-Taktrate in Hz (Video 90000, Audio 48000).</summary>
    public abstract int ClockRate { get; }

    /// <summary>Video: ein Client darf erst an einem Keyframe einsteigen. Audio: sofort.</summary>
    public abstract bool NeedsKeyFrame { get; }

    public abstract IRtpPacketizer CreatePacketizer();

    /// <summary>Der "m="-Abschnitt der SDP inklusive "a=control".</summary>
    public abstract string BuildSdpSection();

    public virtual void RequestKeyFrame()
    {
    }

    public void AddSession(RtspSession session)
    {
        lock (_lock)
        {
            if (!_sessions.Contains(session))
                _sessions = _sessions.Append(session).ToArray();

            OnSessionsChanged(_sessions.Length);
        }
    }

    public void RemoveSession(RtspSession session)
    {
        lock (_lock)
        {
            _sessions = _sessions.Where(s => s != session).ToArray();
            OnSessionsChanged(_sessions.Length);
        }
    }

    /// <summary>Wird (unter Sperre) aufgerufen, wenn sich die Zahl der spielenden Clients ändert.</summary>
    protected virtual void OnSessionsChanged(int count)
    {
    }

    public virtual void Dispose()
    {
        foreach (var session in _sessions)
            session.Dispose();
    }
}

/// <summary>Ein RTSP-Pfad (z. B. "/desktop") mit seinem Videotrack und – falls vorhanden – dem gemeinsamen Audiotrack.</summary>
internal sealed class RtspMount
{
    public string Path { get; }
    public H264Track Video { get; }
    public MediaTrack? Audio { get; }

    public RtspMount(string path, H264Track video, MediaTrack? audio)
    {
        Path = path;
        Video = video;
        Audio = audio;
    }

    public MediaTrack? FindTrack(int trackId)
    {
        if (trackId == Video.TrackId)
            return Video;

        return Audio != null && Audio.TrackId == trackId ? Audio : null;
    }

    public string BuildSdp(string serverAddress)
    {
        var sb = new StringBuilder();
        sb.Append("v=0\r\n");
        sb.Append($"o=- {DateTimeOffset.UtcNow.ToUnixTimeSeconds()} 1 IN IP4 {serverAddress}\r\n");
        sb.Append($"s={Video.Name}\r\n");
        sb.Append("c=IN IP4 0.0.0.0\r\n");
        sb.Append("t=0 0\r\n");
        sb.Append("a=control:*\r\n");
        sb.Append(Video.BuildSdpSection());

        if (Audio != null)
            sb.Append(Audio.BuildSdpSection());

        return sb.ToString();
    }
}
