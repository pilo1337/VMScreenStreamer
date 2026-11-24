using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Ein Client, der einen Track abspielt (Video oder Audio). Eigene Warteschlange und eigener Sendethread,
/// damit ein langsamer Client weder den Encoder noch andere Clients aufhält. Läuft die Warteschlange voll,
/// werden Bilder verworfen, bis der nächste Keyframe da ist (der sofort angefordert wird).
/// Zusätzlich sendet die Session RTCP-Sender-Reports: Sie ordnen dem RTP-Zeitstempel dieses Tracks
/// eine Uhrzeit zu, und genau darüber richtet der Player Bild und Ton aufeinander aus.
/// </summary>
internal sealed class RtspSession : IDisposable
{
    private const int RtcpIntervalMs = 1000;

    private readonly MediaTrack _track;
    private readonly RtspConnection _connection;

    private readonly bool _interleaved;
    private readonly int _rtpChannel;
    private readonly UdpClient? _udp;      // RTP
    private readonly UdpClient? _rtcpUdp;  // RTCP (Port + 1)
    private readonly IPEndPoint? _udpTarget;
    private readonly IPEndPoint? _rtcpTarget;

    private readonly Channel<AccessUnit> _queue = Channel.CreateBounded<AccessUnit>(
        new BoundedChannelOptions(30)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite schlägt bei voller Queue fehl
            SingleReader = true,
            SingleWriter = true
        });

    private readonly IRtpPacketizer _packetizer;
    private readonly CancellationTokenSource _cts = new();

    // Muss in RTP-Paketen und Sender-Reports identisch sein, sonst stimmt die Zuordnung nicht.
    private readonly uint _timestampBase = (uint)Random.Shared.NextInt64(0, uint.MaxValue);

    private Task? _sender;
    private Task? _rtcp;
    private volatile bool _playing;
    private volatile bool _waitForKeyFrame;
    private bool _disposed;

    private long _packetCount;
    private long _octetCount;

    public int TrackId => _track.TrackId;
    public bool IsInterleaved => _interleaved;
    public int RtpChannel => _rtpChannel;
    public uint Ssrc => _packetizer.Ssrc;

    public int ServerRtpPort => ((IPEndPoint)_udp!.Client.LocalEndPoint!).Port;
    public int ServerRtcpPort => ((IPEndPoint)_rtcpUdp!.Client.LocalEndPoint!).Port;

    /// <summary>RTP über die RTSP-TCP-Verbindung (interleaved). RTCP läuft auf dem Folgekanal.</summary>
    public RtspSession(MediaTrack track, RtspConnection connection, int rtpChannel)
    {
        _track = track;
        _packetizer = track.CreatePacketizer();
        _waitForKeyFrame = track.NeedsKeyFrame;
        _connection = connection;
        _interleaved = true;
        _rtpChannel = rtpChannel;
    }

    /// <summary>RTP/RTCP über UDP an die vom Client genannten Ports.</summary>
    public RtspSession(
        MediaTrack track,
        RtspConnection connection,
        IPAddress clientAddress,
        int clientRtpPort,
        int clientRtcpPort)
    {
        _track = track;
        _packetizer = track.CreatePacketizer();
        _waitForKeyFrame = track.NeedsKeyFrame;
        _connection = connection;
        _interleaved = false;

        (_udp, _rtcpUdp) = BindPortPair();
        _udpTarget = new IPEndPoint(clientAddress, clientRtpPort);
        _rtcpTarget = new IPEndPoint(clientAddress, clientRtcpPort);
    }

    /// <summary>RTP auf einem geraden Port, RTCP auf dem nächsten (so erwarten es die Clients).</summary>
    private static (UdpClient Rtp, UdpClient Rtcp) BindPortPair()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var port = Random.Shared.Next(15000, 30000) & ~1;
            UdpClient? rtp = null;

            try
            {
                rtp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                var rtcp = new UdpClient(new IPEndPoint(IPAddress.Any, port + 1));
                return (rtp, rtcp);
            }
            catch (SocketException)
            {
                rtp?.Dispose();
            }
        }

        throw new IOException("Kein freies UDP-Portpaar gefunden.");
    }

    public void Play()
    {
        _waitForKeyFrame = _track.NeedsKeyFrame;
        _playing = true;

        // Der erste Sender-Report geht sofort raus, noch vor dem ersten Datenpaket.
        _rtcp ??= Task.Run(RtcpLoopAsync);
        _sender ??= Task.Run(SendLoopAsync);

        _track.AddSession(this);
        _track.RequestKeyFrame(); // nur Video: sofort einen IDR-Frame zum Einstieg
    }

    public void Pause()
    {
        _playing = false;
        _track.RemoveSession(this);
    }

    /// <summary>Aufruf aus dem Encoder-Thread; nicht blockierend.</summary>
    public void Enqueue(AccessUnit unit)
    {
        if (!_playing)
            return;

        // Nach dem Start oder einem Überlauf erst wieder mit einem Keyframe einsteigen.
        if (_waitForKeyFrame && !unit.IsKeyFrame)
            return;

        if (_queue.Writer.TryWrite(unit))
        {
            if (unit.IsKeyFrame)
                _waitForKeyFrame = false;
        }
        else if (_track.NeedsKeyFrame)
        {
            // Video: Überlauf -> erst wieder an einem (angeforderten) Keyframe einsteigen.
            // Das ist sichtbar als Standbild bis zum nächsten Keyframe, deshalb wird es protokolliert.
            _waitForKeyFrame = true;
            _track.RequestKeyFrame();
            Log.Warning($"RTSP-Track {TrackId}: Sendewarteschlange voll (Client/Netz zu langsam), warte auf neuen Keyframe.");
        }
        // Audio: Frame verwerfen; der nächste AAC-Frame ist sofort wieder ein gültiger Einstieg.
    }

    // ------------------------------------------------------------------
    // RTP
    // ------------------------------------------------------------------

    private async Task SendLoopAsync()
    {
        var token = _cts.Token;

        try
        {
            await foreach (var unit in _queue.Reader.ReadAllAsync(token))
            {
                var timestamp = unchecked(_timestampBase + (uint)unit.RtpTimestamp);

                foreach (var rtpLength in _packetizer.Packetize(unit, timestamp))
                    await SendPacketAsync(rtpLength, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }
        catch (Exception ex)
        {
            Log.Debug($"RTSP-Track {TrackId} beendet: {ex.Message}");
            _connection.Close();
        }
    }

    private async Task SendPacketAsync(int rtpLength, CancellationToken token)
    {
        var buffer = _packetizer.Buffer;

        Interlocked.Increment(ref _packetCount);
        Interlocked.Add(ref _octetCount, rtpLength - RtpHeader.Size);

        if (_interleaved)
        {
            buffer[0] = (byte)'$';
            buffer[1] = (byte)_rtpChannel;
            buffer[2] = (byte)(rtpLength >> 8);
            buffer[3] = (byte)rtpLength;

            await _connection.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, 4 + rtpLength), token);
            return;
        }

        try
        {
            await _udp!.SendAsync(new ReadOnlyMemory<byte>(buffer, 4, rtpLength), _udpTarget!, token);
        }
        catch (SocketException)
        {
            // z. B. ICMP "Port unreachable" des Clients – die Session endet mit der RTSP-Verbindung.
        }
    }

    // ------------------------------------------------------------------
    // RTCP
    // ------------------------------------------------------------------

    private async Task RtcpLoopAsync()
    {
        var token = _cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_playing)
                    await SendSenderReportAsync(token);

                await Task.Delay(RtcpIntervalMs, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }
        catch (Exception ex)
        {
            Log.Debug($"RTCP Track {TrackId} beendet: {ex.Message}");
        }
    }

    private async Task SendSenderReportAsync(CancellationToken token)
    {
        var report = BuildSenderReport();

        if (_interleaved)
        {
            var frame = new byte[4 + report.Length];
            frame[0] = (byte)'$';
            frame[1] = (byte)(_rtpChannel + 1);
            frame[2] = (byte)(report.Length >> 8);
            frame[3] = (byte)report.Length;
            Buffer.BlockCopy(report, 0, frame, 4, report.Length);

            await _connection.WriteAsync(frame, token);
            return;
        }

        try
        {
            await _rtcpUdp!.SendAsync(report, _rtcpTarget!, token);
        }
        catch (SocketException)
        {
            // Client lauscht (noch) nicht auf RTCP – nächster Report in einer Sekunde.
        }
    }

    /// <summary>
    /// Sender Report (RFC 3550) + SDES/CNAME als Compound-Paket. Er sagt: "Zu dieser Uhrzeit (NTP) gehört
    /// dieser RTP-Zeitstempel". Weil Video und Audio denselben Uhrenursprung haben, kann der Player die
    /// beiden Tracks damit zeitlich zueinander ausrichten.
    /// </summary>
    private byte[] BuildSenderReport()
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var (ntpSeconds, ntpFraction) = MediaClock.ToNtp(nowTicks);
        var rtpNow = unchecked(_timestampBase + (uint)MediaClock.ToUnits(nowTicks, _track.ClockRate));

        var cname = System.Text.Encoding.ASCII.GetBytes($"vmstreamer@{Environment.MachineName}");
        if (cname.Length > 100)
            Array.Resize(ref cname, 100);

        // SDES-Chunk: SSRC + Item (Typ 1, Länge, Text) + mindestens ein Null-Byte, aufgefüllt auf 4 Byte.
        var chunkLength = (4 + 2 + cname.Length + 1 + 3) & ~3;
        var sdesLength = 4 + chunkLength;

        var packet = new byte[28 + sdesLength];
        var span = packet.AsSpan();

        // --- Sender Report ---
        packet[0] = 0x80; // V=2, P=0, RC=0
        packet[1] = 200;  // SR
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], 6); // Länge in 32-Bit-Wörtern minus 1
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], _packetizer.Ssrc);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], ntpSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], ntpFraction);
        BinaryPrimitives.WriteUInt32BigEndian(span[16..], rtpNow);
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], (uint)Interlocked.Read(ref _packetCount));
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], (uint)Interlocked.Read(ref _octetCount));

        // --- SDES ---
        var offset = 28;
        packet[offset + 0] = 0x81; // V=2, P=0, SC=1
        packet[offset + 1] = 202;  // SDES
        BinaryPrimitives.WriteUInt16BigEndian(span[(offset + 2)..], (ushort)(sdesLength / 4 - 1));
        BinaryPrimitives.WriteUInt32BigEndian(span[(offset + 4)..], _packetizer.Ssrc);
        packet[offset + 8] = 1; // CNAME
        packet[offset + 9] = (byte)cname.Length;
        Buffer.BlockCopy(cname, 0, packet, offset + 10, cname.Length);
        // Rest bleibt 0 (Terminator + Auffüllung)

        return packet;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _playing = false;

        _track.RemoveSession(this);
        _queue.Writer.TryComplete();
        _cts.Cancel();
        _udp?.Dispose();
        _rtcpUdp?.Dispose();
    }
}
