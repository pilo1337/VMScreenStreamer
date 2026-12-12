using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VmScreenStreamer.Streaming;

internal enum RtspAuthResult
{
    Success,

    /// <summary>Falsche Zugangsdaten oder ungültige Anmeldung.</summary>
    Failed,

    /// <summary>Digest: Die Nonce ist abgelaufen. Kein Fehler des Nutzers; der Client holt sich mit der neuen Herausforderung eine neue.</summary>
    StaleNonce
}

/// <summary>
/// Prüft die Anmeldung von RTSP-Clients (RFC 2326 / RFC 7616): Digest (Standard, das Passwort wird nicht im Klartext
/// übertragen) oder Basic. Es gibt genau einen Benutzer, aus der settings.json.
///
/// Die Digest-Nonce ist zustandslos: Zeitstempel plus HMAC mit einem beim Start erzeugten Geheimnis. Dadurch muss der Server
/// keine Liste ausgegebener Nonces führen, und gefälschte oder abgelaufene Nonces werden erkannt.
/// </summary>
internal sealed class RtspAuthenticator
{
    public const string Realm = "VM Screen Streamer";

    private static readonly TimeSpan NonceLifetime = TimeSpan.FromMinutes(10);

    private static readonly Regex ParameterPattern =
        new("(?<key>[A-Za-z0-9_-]+)\\s*=\\s*(?:\"(?<quoted>[^\"]*)\"|(?<plain>[^\\s,]+))", RegexOptions.Compiled);

    private readonly string _username;
    private readonly string _password;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

    public bool UseDigest { get; }

    public string Username => _username;

    public string ModeName => UseDigest ? "Digest" : "Basic";

    public RtspAuthenticator(string username, string password, bool useDigest)
    {
        _username = username;
        _password = password;
        UseDigest = useDigest;
    }

    /// <summary>Die "WWW-Authenticate"-Kopfzeile für eine 401-Antwort.</summary>
    public (string Name, string Value)[] CreateChallenge(bool stale = false)
    {
        if (!UseDigest)
            return new[] { ("WWW-Authenticate", $"Basic realm=\"{Realm}\"") };

        var value = $"Digest realm=\"{Realm}\", nonce=\"{CreateNonce()}\", algorithm=MD5, qop=\"auth\"";

        if (stale)
            value += ", stale=true";

        return new[] { ("WWW-Authenticate", value) };
    }

    /// <summary>Prüft den Wert der "Authorization"-Kopfzeile einer Anfrage mit der angegebenen RTSP-Methode.</summary>
    public RtspAuthResult Validate(string method, string authorization, out string? claimedUser)
    {
        claimedUser = null;

        var space = authorization.IndexOf(' ');

        if (space <= 0)
            return RtspAuthResult.Failed;

        var scheme = authorization[..space];
        var rest = authorization[(space + 1)..].Trim();

        if (UseDigest && scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))
            return ValidateDigest(method, rest, out claimedUser);

        if (!UseDigest && scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            return ValidateBasic(rest, out claimedUser);

        return RtspAuthResult.Failed; // anderes Verfahren als konfiguriert
    }

    // ------------------------------------------------------------------
    // Basic
    // ------------------------------------------------------------------

    private RtspAuthResult ValidateBasic(string encoded, out string? claimedUser)
    {
        claimedUser = null;

        string decoded;

        try
        {
            decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return RtspAuthResult.Failed;
        }

        var colon = decoded.IndexOf(':');

        if (colon < 0)
            return RtspAuthResult.Failed;

        claimedUser = decoded[..colon];
        var password = decoded[(colon + 1)..];

        var userOk = ConstantTimeEquals(claimedUser, _username);
        var passwordOk = ConstantTimeEquals(password, _password);

        return userOk && passwordOk ? RtspAuthResult.Success : RtspAuthResult.Failed;
    }

    // ------------------------------------------------------------------
    // Digest
    // ------------------------------------------------------------------

    private RtspAuthResult ValidateDigest(string method, string parameters, out string? claimedUser)
    {
        claimedUser = null;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in ParameterPattern.Matches(parameters))
        {
            values[match.Groups["key"].Value] = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["plain"].Value;
        }

        if (!values.TryGetValue("username", out var username) ||
            !values.TryGetValue("realm", out var realm) ||
            !values.TryGetValue("nonce", out var nonce) ||
            !values.TryGetValue("uri", out var uri) ||
            !values.TryGetValue("response", out var response))
        {
            return RtspAuthResult.Failed;
        }

        claimedUser = username;

        if (values.TryGetValue("algorithm", out var algorithm) &&
            !algorithm.Equals("MD5", StringComparison.OrdinalIgnoreCase))
        {
            return RtspAuthResult.Failed;
        }

        if (!string.Equals(realm, Realm, StringComparison.Ordinal))
            return RtspAuthResult.Failed;

        var nonceState = CheckNonce(nonce);

        if (nonceState == NonceState.Invalid)
            return RtspAuthResult.Failed;

        // Antwort nach RFC 2617/7616 selbst berechnen und mit der des Clients vergleichen.
        var ha1 = Md5Hex($"{_username}:{Realm}:{_password}");
        var ha2 = Md5Hex($"{method}:{uri}");

        string expected;

        if (values.TryGetValue("qop", out var qop) && qop.Equals("auth", StringComparison.OrdinalIgnoreCase))
        {
            if (!values.TryGetValue("nc", out var nc) || !values.TryGetValue("cnonce", out var cnonce))
                return RtspAuthResult.Failed;

            expected = Md5Hex($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}");
        }
        else
        {
            // Ältere Clients ohne qop (RFC 2069).
            expected = Md5Hex($"{ha1}:{nonce}:{ha2}");
        }

        var credentialsOk =
            ConstantTimeEquals(username, _username) &&
            ConstantTimeEquals(response.ToLowerInvariant(), expected);

        if (!credentialsOk)
            return RtspAuthResult.Failed;

        // Zugangsdaten stimmen; ist nur die Nonce abgelaufen, bekommt der Client eine neue (stale=true).
        return nonceState == NonceState.Expired ? RtspAuthResult.StaleNonce : RtspAuthResult.Success;
    }

    // ------------------------------------------------------------------
    // Nonce und Hilfsfunktionen
    // ------------------------------------------------------------------

    private enum NonceState { Valid, Expired, Invalid }

    private string CreateNonce()
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString("x");
        return stamp + "-" + NonceMac(stamp);
    }

    private NonceState CheckNonce(string nonce)
    {
        var dash = nonce.IndexOf('-');

        if (dash <= 0)
            return NonceState.Invalid;

        var stamp = nonce[..dash];

        if (!ConstantTimeEquals(nonce[(dash + 1)..], NonceMac(stamp)))
            return NonceState.Invalid; // nicht von diesem Server ausgestellt

        if (!long.TryParse(stamp, System.Globalization.NumberStyles.HexNumber, null, out var seconds))
            return NonceState.Invalid;

        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);

        return age > NonceLifetime || age < TimeSpan.FromMinutes(-1) ? NonceState.Expired : NonceState.Valid;
    }

    private string NonceMac(string stamp)
    {
        var mac = HMACSHA256.HashData(_secret, System.Text.Encoding.ASCII.GetBytes(stamp));
        return Convert.ToHexString(mac, 0, 16).ToLowerInvariant();
    }

    private static string Md5Hex(string text) =>
        Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Vergleich ohne Zeitunterschied bei früher Abweichung (gegen das Erraten von Passwörtern per Laufzeitmessung).</summary>
    private static bool ConstantTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
}
