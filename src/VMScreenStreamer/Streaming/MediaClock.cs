using System.Diagnostics;

namespace VmScreenStreamer.Streaming;

/// <summary>
/// Die gemeinsame Uhr für Bild und Ton. Alle Zeitpunkte sind Stopwatch-Ticks (monoton, hochauflösend);
/// daraus werden die RTP-Zeitstempel beider Tracks und die NTP-Zeiten der RTCP-Sender-Reports
/// abgeleitet. Weil beide Tracks dieselbe Quelle nutzen, kann der Player sie lippensynchron ausrichten.
/// </summary>
internal static class MediaClock
{
    /// <summary>Nullpunkt der RTP-Zeitachsen (Prozessstart des Streamers).</summary>
    public static readonly long EpochTicks = Stopwatch.GetTimestamp();

    // Wanduhrzeit (Sekunden seit 1900) zum Nullpunkt, nur für die NTP-Angabe in den Sender-Reports.
    private static readonly double NtpEpochSeconds =
        (DateTime.UtcNow - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    /// <summary>Zeitpunkt in RTP-Einheiten der jeweiligen Taktrate (Video 90000, Audio 48000) seit dem Nullpunkt.</summary>
    public static long ToUnits(long ticks, int clockRate)
    {
        var diff = ticks - EpochTicks;
        var frequency = Stopwatch.Frequency;

        // In zwei Teilen gerechnet, damit auch nach Wochen Laufzeit nichts überläuft.
        return diff / frequency * clockRate + diff % frequency * clockRate / frequency;
    }

    /// <summary>NTP-Zeitstempel (32 Bit Sekunden, 32 Bit Bruchteil) für einen Zeitpunkt.</summary>
    public static (uint Seconds, uint Fraction) ToNtp(long ticks)
    {
        var total = NtpEpochSeconds + (double)(ticks - EpochTicks) / Stopwatch.Frequency;
        var seconds = Math.Floor(total);
        var fraction = total - seconds;

        return ((uint)(ulong)seconds, (uint)(fraction * 4294967296.0));
    }
}
