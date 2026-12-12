using System.Net;
using System.Net.Sockets;
using System.Text;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Streaming;

internal sealed record RtspRequest(
    string Method,
    string Uri,
    Dictionary<string, string> Headers)
{
    public string CSeq => Headers.TryGetValue("CSeq", out var value) ? value : "0";
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Eine RTSP-Steuerverbindung (TCP). Versteht OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, TEARDOWN
/// sowie GET_/SET_PARAMETER (Keepalive). Eine Verbindung = eine Session = ein Videotrack.
/// </summary>
internal sealed class RtspConnection : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;

    private readonly RtspServer _server;
    private readonly TcpClient _client;
    private readonly NetworkStream _network;
    private readonly BufferedStream _input;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _oneByte = new byte[1];

    private readonly Dictionary<int, RtspSession> _sessions = new();

    // Anmeldung: Ist sie auf dieser TCP-Verbindung einmal gelungen, gilt sie für den Rest der Verbindung.
    private bool _authenticated;
    private int _failedLogins;
    private readonly string _sessionId = Random.Shared.NextInt64(0x10000000, 0xFFFFFFFF).ToString("X8");

    private string SessionHeader => _sessionId + ";timeout=60";

    public string RemoteName { get; }

    public RtspConnection(RtspServer server, TcpClient client)
    {
        _server = server;
        _client = client;
        _network = client.GetStream();
        _input = new BufferedStream(_network, 4096);
        RemoteName = client.Client.RemoteEndPoint?.ToString() ?? "?";
    }

    public async Task RunAsync(CancellationToken token)
    {
        Log.Debug($"RTSP: Verbindung von {RemoteName}.");

        try
        {
            while (!token.IsCancellationRequested)
            {
                var request = await ReadRequestAsync(token);

                if (request == null)
                    break;

                await HandleAsync(request, token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Verbindung beendet.
        }
        catch (Exception ex)
        {
            Log.Error($"RTSP {RemoteName}: {ex}");
        }
        finally
        {
            DisposeSessions();
            Log.Debug($"RTSP: Verbindung {RemoteName} beendet.");
        }
    }

    // ------------------------------------------------------------------
    // Anfragen verarbeiten
    // ------------------------------------------------------------------

    private async Task HandleAsync(RtspRequest request, CancellationToken token)
    {
        var cseq = request.CSeq;

        if (!await IsAuthorizedAsync(request, cseq, token))
            return;

        switch (request.Method.ToUpperInvariant())
        {
            case "OPTIONS":
                await RespondAsync(200, "OK", cseq, token,
                    headers: [("Public", "OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, TEARDOWN, GET_PARAMETER, SET_PARAMETER")]);
                break;

            case "DESCRIBE":
            {
                if (!_server.TryFind(request.Uri, out var mount, out _))
                {
                    await RespondAsync(404, "Not Found", cseq, token);
                    break;
                }

                var serverAddress = (_client.Client.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "0.0.0.0";

                await RespondAsync(200, "OK", cseq, token,
                    headers: [("Content-Base", request.Uri.TrimEnd('/') + "/")],
                    body: mount.BuildSdp(serverAddress),
                    contentType: "application/sdp");
                break;
            }

            case "SETUP":
                await HandleSetupAsync(request, token);
                break;

            case "PLAY":
                if (_sessions.Count == 0)
                {
                    await RespondAsync(454, "Session Not Found", cseq, token);
                    break;
                }

                foreach (var session in _sessions.Values)
                    session.Play();

                Log.Info($"RTSP {RemoteName}: PLAY {request.Uri} ({_sessions.Count} Track(s))");

                await RespondAsync(200, "OK", cseq, token,
                    headers: [("Session", SessionHeader), ("Range", "npt=0.000-")]);
                break;

            case "PAUSE":
                foreach (var session in _sessions.Values)
                    session.Pause();

                await RespondAsync(200, "OK", cseq, token, headers: [("Session", SessionHeader)]);
                break;

            case "TEARDOWN":
                DisposeSessions();
                await RespondAsync(200, "OK", cseq, token);
                Close(); // Client hat sich abgemeldet -> Schleife endet
                break;

            case "GET_PARAMETER":
            case "SET_PARAMETER":
                await RespondAsync(200, "OK", cseq, token,
                    headers: _sessions.Count > 0 ? new[] { ("Session", SessionHeader) } : null);
                break;

            default:
                await RespondAsync(501, "Not Implemented", cseq, token);
                break;
        }
    }

    /// <summary>
    /// Prüft die Anmeldung. OPTIONS und TEARDOWN bleiben frei (sie geben nichts preis). Fehlt die Anmeldung oder ist sie
    /// falsch, wird mit 401 und der Herausforderung geantwortet und false geliefert. Die erste Anfrage eines Clients
    /// ohne Anmeldedaten ist normal (er bekommt die Herausforderung) und zählt nicht als Fehlversuch.
    /// </summary>
    private async Task<bool> IsAuthorizedAsync(RtspRequest request, string cseq, CancellationToken token)
    {
        var authenticator = _server.Authenticator;

        if (authenticator == null || _authenticated)
            return true;

        var method = request.Method.ToUpperInvariant();

        if (method is "OPTIONS" or "TEARDOWN")
            return true;

        var stale = false;
        var header = request.Header("Authorization");

        if (header != null)
        {
            var result = authenticator.Validate(request.Method, header, out var claimedUser);

            if (result == RtspAuthResult.Success)
            {
                _authenticated = true;
                Log.Debug($"RTSP {RemoteName}: angemeldet als '{claimedUser}'.");
                return true;
            }

            if (result == RtspAuthResult.StaleNonce)
            {
                stale = true; // Zugangsdaten stimmen, nur die Nonce ist abgelaufen: neue Herausforderung, kein Fehlversuch
            }
            else
            {
                Log.Warning($"RTSP {RemoteName}: Anmeldung fehlgeschlagen (Benutzer '{claimedUser}').");
                _failedLogins++;

                // Probieren bremsen und nach mehreren Fehlversuchen die Verbindung trennen.
                await Task.Delay(500, token);

                if (_failedLogins >= 5)
                {
                    Log.Warning($"RTSP {RemoteName}: zu viele Fehlversuche, Verbindung wird getrennt.");
                    Close();
                    return false;
                }
            }
        }

        await RespondAsync(401, "Unauthorized", cseq, token, headers: authenticator.CreateChallenge(stale));
        return false;
    }

    private async Task HandleSetupAsync(RtspRequest request, CancellationToken token)
    {
        var cseq = request.CSeq;

        if (!_server.TryFind(request.Uri, out var mount, out var trackId))
        {
            await RespondAsync(404, "Not Found", cseq, token);
            return;
        }

        // Ohne "trackID=" im URI (Aggregat-URL) ist der Videotrack gemeint.
        var track = mount!.FindTrack(trackId < 0 ? mount.Video.TrackId : trackId);

        if (track == null)
        {
            await RespondAsync(404, "Not Found", cseq, token);
            return;
        }

        if (!TryParseTransport(request.Header("Transport") ?? "", out var interleaved, out var channel, out var clientPort, out var clientRtcpPort))
        {
            await RespondAsync(461, "Unsupported Transport", cseq, token);
            return;
        }

        string transport;
        RtspSession session;

        if (interleaved)
        {
            session = new RtspSession(track, this, channel);
            transport = $"RTP/AVP/TCP;unicast;interleaved={channel}-{channel + 1};ssrc={session.Ssrc:X8}";
        }
        else
        {
            var address = (_client.Client.RemoteEndPoint as IPEndPoint)?.Address;

            if (address != null && address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
            {
                // UDP wird nur über IPv4 angeboten; der Client soll auf TCP ausweichen.
                await RespondAsync(461, "Unsupported Transport", cseq, token);
                return;
            }

            session = new RtspSession(track, this, address, clientPort, clientRtcpPort, _server.UdpPacingBytesPerSecond);
            transport = $"RTP/AVP;unicast;client_port={clientPort}-{clientRtcpPort};" +
                        $"server_port={session.ServerRtpPort}-{session.ServerRtcpPort};ssrc={session.Ssrc:X8}";
        }

        if (_sessions.Remove(track.TrackId, out var previous))
            previous.Dispose();

        _sessions[track.TrackId] = session;
        Log.Info($"RTSP {RemoteName}: SETUP {mount.Path} Track {track.TrackId} ({(interleaved ? "TCP" : "UDP")}).");

        await RespondAsync(200, "OK", cseq, token,
            headers: [("Transport", transport), ("Session", SessionHeader)]);
    }

    private static bool TryParseTransport(
        string header,
        out bool interleaved,
        out int channel,
        out int clientPort,
        out int clientRtcpPort)
    {
        interleaved = false;
        channel = 0;
        clientPort = 0;
        clientRtcpPort = 0;

        // Clients können mehrere Alternativen kommasepariert anbieten; die erste brauchbare gewinnt.
        foreach (var option in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = option.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (parts.Length == 0 || !parts[0].StartsWith("RTP/AVP", StringComparison.OrdinalIgnoreCase))
                continue;

            if (parts.Any(p => p.Equals("multicast", StringComparison.OrdinalIgnoreCase)))
                continue;

            var tcp = parts[0].EndsWith("/TCP", StringComparison.OrdinalIgnoreCase);
            var interleavedChannel = 0;
            var port = 0;
            var rtcpPort = 0;

            foreach (var part in parts.Skip(1))
            {
                if (part.StartsWith("interleaved=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(part["interleaved=".Length..].Split('-')[0], out interleavedChannel);
                else if (part.StartsWith("client_port=", StringComparison.OrdinalIgnoreCase))
                {
                    var ports = part["client_port=".Length..].Split('-');
                    int.TryParse(ports[0], out port);

                    if (ports.Length < 2 || !int.TryParse(ports[1], out rtcpPort))
                        rtcpPort = port + 1;
                }
            }

            if (tcp)
            {
                interleaved = true;
                channel = interleavedChannel;
                return true;
            }

            if (port > 0)
            {
                clientPort = port;
                clientRtcpPort = rtcpPort > 0 ? rtcpPort : port + 1;
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------------------
    // Senden
    // ------------------------------------------------------------------

    private async Task RespondAsync(
        int code,
        string reason,
        string cseq,
        CancellationToken token,
        (string Name, string Value)[]? headers = null,
        string? body = null,
        string? contentType = null)
    {
        var sb = new StringBuilder();
        sb.Append($"RTSP/1.0 {code} {reason}\r\n");
        sb.Append($"CSeq: {cseq}\r\n");
        sb.Append("Server: VM-Screen-Streamer\r\n");

        if (headers != null)
        {
            foreach (var (name, value) in headers)
                sb.Append($"{name}: {value}\r\n");
        }

        if (body != null)
        {
            sb.Append($"Content-Type: {contentType}\r\n");
            sb.Append($"Content-Length: {System.Text.Encoding.ASCII.GetByteCount(body)}\r\n");
        }

        sb.Append("\r\n");

        if (body != null)
            sb.Append(body);

        await WriteAsync(System.Text.Encoding.UTF8.GetBytes(sb.ToString()), token);
    }

    /// <summary>Serialisiert alle Schreibzugriffe (RTSP-Antworten und interleaved RTP).</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        await _writeLock.WaitAsync(token);

        try
        {
            await _network.WriteAsync(data, token);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // Lesen
    // ------------------------------------------------------------------

    private async Task<RtspRequest?> ReadRequestAsync(CancellationToken token)
    {
        while (true)
        {
            var first = await ReadByteAsync(token);

            if (first < 0)
                return null;

            if (first == '$')
            {
                // Interleaved-Daten vom Client (RTCP Receiver Reports) – lesen und verwerfen.
                var header = new byte[3];
                await ReadExactAsync(header, token);
                await SkipAsync((header[1] << 8) | header[2], token);
                continue;
            }

            if (first == '\r' || first == '\n')
                continue;

            var requestLine = await ReadLineAsync((char)first, token);

            if (requestLine == null)
                return null;

            var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2)
                continue;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var total = requestLine.Length;

            while (true)
            {
                var line = await ReadLineAsync(null, token);

                if (line == null)
                    return null;

                if (line.Length == 0)
                    break;

                total += line.Length;

                if (total > MaxHeaderBytes)
                    return null;

                var colon = line.IndexOf(':');

                if (colon > 0)
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            if (headers.TryGetValue("Content-Length", out var lengthText) &&
                int.TryParse(lengthText, out var contentLength) &&
                contentLength > 0)
            {
                await SkipAsync(Math.Min(contentLength, MaxHeaderBytes), token);
            }

            return new RtspRequest(parts[0], parts[1], headers);
        }
    }

    private async Task<string?> ReadLineAsync(char? firstChar, CancellationToken token)
    {
        var sb = new StringBuilder();

        if (firstChar.HasValue)
            sb.Append(firstChar.Value);

        while (true)
        {
            var b = await ReadByteAsync(token);

            if (b < 0)
                return null;

            if (b == '\n')
                break;

            if (b != '\r')
                sb.Append((char)b);

            if (sb.Length > MaxHeaderBytes)
                return null;
        }

        return sb.ToString();
    }

    private async Task<int> ReadByteAsync(CancellationToken token)
    {
        var read = await _input.ReadAsync(_oneByte.AsMemory(0, 1), token);
        return read == 0 ? -1 : _oneByte[0];
    }

    private async Task ReadExactAsync(byte[] buffer, CancellationToken token)
    {
        var offset = 0;

        while (offset < buffer.Length)
        {
            var read = await _input.ReadAsync(buffer.AsMemory(offset), token);

            if (read == 0)
                throw new IOException("Verbindung geschlossen.");

            offset += read;
        }
    }

    private async Task SkipAsync(int count, CancellationToken token)
    {
        var buffer = new byte[Math.Min(Math.Max(count, 1), 4096)];

        while (count > 0)
        {
            var read = await _input.ReadAsync(buffer.AsMemory(0, Math.Min(count, buffer.Length)), token);

            if (read == 0)
                throw new IOException("Verbindung geschlossen.");

            count -= read;
        }
    }

    public void Close()
    {
        try
        {
            _client.Close();
        }
        catch
        {
            // Bereits geschlossen.
        }
    }

    private void DisposeSessions()
    {
        foreach (var session in _sessions.Values)
            session.Dispose();

        _sessions.Clear();
    }

    public void Dispose()
    {
        DisposeSessions();
        Close();
    }
}
