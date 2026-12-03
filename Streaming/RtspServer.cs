using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using VmScreenStreamer.Encoding;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Minimaler RTSP-Server (RFC 2326) für H.264: ein Pfad pro Stream-Profil, RTP über UDP oder TCP-interleaved.
/// Keine Authentifizierung, keine RTCP-Sender-Reports.
/// </summary>
public sealed class RtspServer : IRtspServer
{
    private readonly StreamerSettings _settings;
    private readonly Dictionary<string, RtspMount> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<RtspConnection, byte> _connections = new();

    private readonly AacTrack? _audioTrack;

    /// <summary>null = kein Passwortschutz.</summary>
    internal RtspAuthenticator? Authenticator { get; }

    /// <summary>Höchstrate (Bytes/s) für große UDP-Bilder; 0 = kein Pacing.</summary>
    internal int UdpPacingBytesPerSecond => _settings.UdpPacingMbit > 0 ? _settings.UdpPacingMbit * 125_000 : 0;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    /// <param name="audioEncoder">Gemeinsamer AAC-Encoder für alle Pfade; null = nur Video.</param>
    public RtspServer(StreamerSettings settings, IEnumerable<IFfmpegEncoder> encoders, AacEncoder? audioEncoder = null)
    {
        _settings = settings;

        // Zuerst prüfen: Eine unvollständige Konfiguration darf nicht stillschweigend ungeschützt streamen.
        var hasUser = !string.IsNullOrEmpty(settings.RtspUsername);
        var hasPassword = !string.IsNullOrEmpty(settings.RtspPassword);

        if (hasUser != hasPassword)
        {
            throw new InvalidOperationException(
                "RtspUsername und RtspPassword müssen beide gesetzt oder beide leer sein. " +
                "Der Stream wird nicht ungeschützt gestartet.");
        }

        if (hasUser)
        {
            Authenticator = new RtspAuthenticator(
                settings.RtspUsername!,
                settings.RtspPassword!,
                settings.RtspAuthentication == RtspAuthMode.Digest);
        }

        _audioTrack = audioEncoder != null ? new AacTrack(audioEncoder, settings.AudioOffsetMs) : null;

        foreach (var encoder in encoders)
        {
            var path = NormalizePath(encoder.ProfilePath);
            _mounts[path] = new RtspMount(path, new H264Track(encoder, settings.StreamOnDemand), _audioTrack);
        }
    }

    /// <summary>Die URLs, unter denen die Streams erreichbar sind (ohne Zugangsdaten, auch für das Log geeignet).</summary>
    public IReadOnlyList<string> Urls => BuildUrls(includeCredentials: false);

    /// <summary>Wie <see cref="Urls"/>, aber mit eingebettetem Benutzer und Passwort – nur für die Zwischenablage, nie fürs Log.</summary>
    public IReadOnlyList<string> UrlsWithCredentials => BuildUrls(includeCredentials: true);

    private List<string> BuildUrls(bool includeCredentials)
    {
        var credentials = includeCredentials && Authenticator != null
            ? $"{Uri.EscapeDataString(_settings.RtspUsername!)}:{Uri.EscapeDataString(_settings.RtspPassword!)}@"
            : "";

        return _mounts.Keys
            .Select(path => $"rtsp://{credentials}{Dns.GetHostName()}:{_settings.RtspPort}{path}")
            .ToList();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_listener != null)
            return Task.CompletedTask;

        var listener = TcpListener.Create(_settings.RtspPort); // Dual-Stack (IPv4+IPv6), falls verfügbar
        listener.Start(); // wirft SocketException, wenn der Port belegt ist

        _listener = listener;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));

        Log.Info($"RTSP-Server lauscht auf Port {_settings.RtspPort}: {string.Join(", ", Urls)}");
        Log.Info(Authenticator != null
            ? $"RTSP-Anmeldung aktiv ({Authenticator.ModeName}, Benutzer '{Authenticator.Username}')."
            : "RTSP-Anmeldung aus: Jeder im Netz kann den Stream abrufen.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_listener == null)
            return;

        _cts?.Cancel();
        _listener.Stop();
        _listener = null;

        foreach (var connection in _connections.Keys)
            connection.Dispose();

        try
        {
            if (_acceptLoop != null)
                await _acceptLoop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Reguläres Beenden.
        }

        _acceptLoop = null;

        foreach (var mount in _mounts.Values)
            mount.Video.Dispose();

        _audioTrack?.Dispose(); // einmal, er wird von allen Pfaden geteilt
        _mounts.Clear();
        Log.Info("RTSP-Server gestoppt.");
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    /// <summary>
    /// Findet den Mount zu einer Request-URL. <paramref name="trackId"/> ist die Nummer aus ".../trackID=N"
    /// oder -1, wenn die URL den ganzen Pfad (Aggregat) meint.
    /// </summary>
    internal bool TryFind(string uri, [NotNullWhen(true)] out RtspMount? mount, out int trackId)
    {
        mount = null;
        trackId = -1;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return false;

        var path = Uri.UnescapeDataString(parsed.AbsolutePath).TrimEnd('/');

        const string track = "/trackID=";
        var index = path.LastIndexOf(track, StringComparison.OrdinalIgnoreCase);

        if (index >= 0)
        {
            if (!int.TryParse(path[(index + track.Length)..], out trackId))
                return false;

            path = path[..index];
        }

        return _mounts.TryGetValue(NormalizePath(path), out mount);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                client.NoDelay = true;

                _ = HandleClientAsync(client, token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener wurde beendet.
        }
        catch (Exception ex)
        {
            Log.Error($"RTSP-Accept: {ex}");
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        var connection = new RtspConnection(this, client);
        _connections[connection] = 0;

        try
        {
            await connection.RunAsync(token);
        }
        finally
        {
            _connections.TryRemove(connection, out _);
            connection.Dispose();
        }
    }

    private static string NormalizePath(string path)
    {
        path = path.Trim();

        if (!path.StartsWith('/'))
            path = "/" + path;

        return path.Length > 1 ? path.TrimEnd('/') : path;
    }
}
