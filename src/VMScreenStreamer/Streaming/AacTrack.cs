using VmScreenStreamer.Encoding;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Der Audiotrack (AAC-LC, 48 kHz, Stereo). Ein einziger Encoder speist alle RTSP-Pfade;
/// jeder Client bekommt über seine Session die AAC-Frames ab dem Moment seines PLAY.
/// </summary>
internal sealed class AacTrack : MediaTrack
{
    private readonly AacEncoder _encoder;
    private readonly long _offsetUnits;

    public override int TrackId => 1;
    public override int ClockRate => AacEncoder.SampleRate;
    public override bool NeedsKeyFrame => false; // jeder AAC-Frame ist ein Einstiegspunkt

    /// <param name="offsetMs">Feinabgleich: positiv = Ton später (relativ zum Bild), negativ = früher.</param>
    public AacTrack(AacEncoder encoder, int offsetMs = 0)
    {
        _encoder = encoder;
        _offsetUnits = (long)offsetMs * AacEncoder.SampleRate / 1000;
        _encoder.PacketReady += OnPacket;
    }

    public override IRtpPacketizer CreatePacketizer() => new RtpAacPacketizer();

    private void OnPacket(AacPacket packet)
    {
        var sessions = Sessions;

        if (sessions.Length == 0)
            return;

        var unit = new AccessUnit(packet.Data, Array.Empty<(int, int)>(), MediaClock.ToUnits(packet.CaptureTicks, ClockRate) + _offsetUnits, true);

        foreach (var session in sessions)
            session.Enqueue(unit);
    }

    public override string BuildSdpSection()
    {
        var config = Convert.ToHexString(AacEncoder.AudioSpecificConfig);
        var pt = RtpAacPacketizer.PayloadType;

        return $"m=audio 0 RTP/AVP {pt}\r\n" +
               $"a=rtpmap:{pt} mpeg4-generic/{AacEncoder.SampleRate}/{AacEncoder.Channels}\r\n" +
               $"a=fmtp:{pt} streamtype=5;profile-level-id=1;mode=AAC-hbr;" +
               $"sizelength=13;indexlength=3;indexdeltalength=3;config={config}\r\n" +
               $"a=control:trackID={TrackId}\r\n";
    }

    public override void Dispose()
    {
        _encoder.PacketReady -= OnPacket;
        base.Dispose();
    }
}
