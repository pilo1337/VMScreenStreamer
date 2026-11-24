using System.Text;
using VmScreenStreamer.Encoding;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Der Videotrack eines RTSP-Pfads, gespeist von genau einem H.264-Encoder.
/// Merkt sich SPS/PPS für die SDP-Beschreibung und verteilt jede Access-Unit an die spielenden Sessions.
/// </summary>
internal sealed class H264Track : MediaTrack
{
    private readonly IFfmpegEncoder _encoder;

    private volatile byte[]? _sps;
    private volatile byte[]? _pps;

    public string Name => _encoder.ProfileName;

    public override int TrackId => 0;
    public override int ClockRate => 90000;
    public override bool NeedsKeyFrame => true;

    private readonly bool _onDemand;

    /// <param name="onDemand">true: Der Encoder ist nur aktiv, solange mindestens ein Client dieses Profil abspielt.</param>
    public H264Track(IFfmpegEncoder encoder, bool onDemand = false)
    {
        _encoder = encoder;
        _onDemand = onDemand;
        _encoder.PacketReady += OnPacket;
    }

    protected override void OnSessionsChanged(int count)
    {
        if (_onDemand)
            _encoder.IsActive = count > 0;
    }

    public override IRtpPacketizer CreatePacketizer() => new RtpH264Packetizer();

    public override void RequestKeyFrame() => _encoder.RequestKeyFrame();

    private void OnPacket(H264Packet packet)
    {
        var sessions = Sessions;

        if (sessions.Length == 0 && _sps != null && !packet.IsKeyFrame)
            return;

        var data = packet.Data.ToArray(); // die Encoder-Daten sind nur während dieses Aufrufs gültig
        var nals = AnnexB.FindNals(data);

        if (packet.IsKeyFrame)
            CaptureParameterSets(data, nals);

        if (sessions.Length == 0)
            return;

        var unit = new AccessUnit(data, nals, MediaClock.ToUnits(packet.CaptureTicks, ClockRate), packet.IsKeyFrame);

        foreach (var session in sessions)
            session.Enqueue(unit);
    }

    private void CaptureParameterSets(byte[] data, (int Offset, int Length)[] nals)
    {
        foreach (var (offset, length) in nals)
        {
            var type = data[offset] & 0x1F;

            if (type == 7)
                _sps = data.AsSpan(offset, length).ToArray();
            else if (type == 8)
                _pps = data.AsSpan(offset, length).ToArray();
        }
    }

    public override string BuildSdpSection()
    {
        var sps = _sps;
        var pps = _pps;

        var sb = new StringBuilder();
        sb.Append($"m=video 0 RTP/AVP {RtpH264Packetizer.PayloadType}\r\n");
        sb.Append($"a=rtpmap:{RtpH264Packetizer.PayloadType} H264/90000\r\n");
        sb.Append($"a=fmtp:{RtpH264Packetizer.PayloadType} packetization-mode=1");

        // SPS/PPS sind erst nach dem ersten Keyframe bekannt; fehlen sie, kommen sie im Datenstrom.
        if (sps is { Length: >= 4 } && pps is { Length: > 0 })
        {
            sb.Append($";profile-level-id={Convert.ToHexString(sps, 1, 3)}");
            sb.Append($";sprop-parameter-sets={Convert.ToBase64String(sps)},{Convert.ToBase64String(pps)}");
        }

        sb.Append("\r\n");
        sb.Append($"a=control:trackID={TrackId}\r\n");

        return sb.ToString();
    }

    public override void Dispose()
    {
        _encoder.PacketReady -= OnPacket;
        base.Dispose();
    }
}
