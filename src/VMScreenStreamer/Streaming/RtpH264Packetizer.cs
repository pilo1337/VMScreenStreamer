namespace VmScreenStreamer.Streaming;

/// <summary>Hilfsfunktionen für H.264 im Annex-B-Format (Startcodes 00 00 01 / 00 00 00 01).</summary>
internal static class AnnexB
{
    private static ReadOnlySpan<byte> StartCode => new byte[] { 0, 0, 1 };

    /// <summary>Liefert Offset und Länge aller NAL-Units (ohne Startcode).</summary>
    public static (int Offset, int Length)[] FindNals(ReadOnlySpan<byte> data)
    {
        var nals = new List<(int, int)>(8);
        var start = -1;
        var pos = 0;

        while (true)
        {
            var index = data.Slice(pos).IndexOf(StartCode);

            if (index < 0)
                break;

            var startCode = pos + index;

            if (start >= 0)
                Add(nals, data, start, startCode);

            start = startCode + 3;
            pos = start;
        }

        if (start >= 0)
            Add(nals, data, start, data.Length);

        return nals.ToArray();
    }

    private static void Add(List<(int, int)> nals, ReadOnlySpan<byte> data, int start, int end)
    {
        // Das führende Null-Byte eines 4-Byte-Startcodes gehört zum Startcode, nicht zur NAL-Unit.
        while (end > start && data[end - 1] == 0)
            end--;

        if (end > start)
            nals.Add((start, end - start));
    }
}

/// <summary>
/// H.264 nach RFC 6184 (packetization-mode=1): kleine NAL-Units als Single-NAL-Paket, große als FU-A.
/// Pro Client eine Instanz (eigene Sequenznummer und SSRC).
/// </summary>
internal sealed class RtpH264Packetizer : IRtpPacketizer
{
    public const int PayloadType = 96;
    // 1200 statt 1400 Byte: Auch über VPN, Tunnel oder PPPoE (MTU unter 1500) entsteht so keine IP-Fragmentierung.
    // Ein verlorenes Fragment würde sonst das ganze Paket und damit ein Stück des Bildes kosten.
    private const int MaxPayload = 1200;
    private const int Payload = RtpHeader.Offset + RtpHeader.Size; // Beginn der RTP-Nutzdaten im Puffer

    private ushort _sequence = (ushort)Random.Shared.Next(0, ushort.MaxValue);
    private readonly uint _ssrc = (uint)Random.Shared.NextInt64(1, uint.MaxValue);

    public byte[] Buffer { get; } = new byte[Payload + MaxPayload + 16];

    public uint Ssrc => _ssrc;

    public IEnumerable<int> Packetize(AccessUnit unit, uint timestamp)
    {
        var data = unit.Data;
        var nals = unit.Nals;

        var last = -1;
        for (var i = 0; i < nals.Length; i++)
        {
            if ((data[nals[i].Offset] & 0x1F) != 9) // Access-Unit-Delimiter weglassen
                last = i;
        }

        for (var i = 0; i <= last; i++)
        {
            var (offset, length) = nals[i];
            var nalHeader = data[offset];

            if ((nalHeader & 0x1F) == 9)
                continue;

            var isLastNal = i == last;

            if (length <= MaxPayload)
            {
                RtpHeader.Write(Buffer, PayloadType, isLastNal, _sequence++, timestamp, _ssrc);
                Array.Copy(data, offset, Buffer, Payload, length);
                yield return RtpHeader.Size + length;
                continue;
            }

            // FU-A: Das NAL-Header-Byte wird auf Indikator + FU-Header aufgeteilt.
            var position = offset + 1;
            var remaining = length - 1;
            var first = true;

            while (remaining > 0)
            {
                var chunk = Math.Min(MaxPayload - 2, remaining);
                var end = chunk == remaining;

                RtpHeader.Write(Buffer, PayloadType, end && isLastNal, _sequence++, timestamp, _ssrc);

                Buffer[Payload] = (byte)((nalHeader & 0xE0) | 28);
                Buffer[Payload + 1] = (byte)((first ? 0x80 : 0) | (end ? 0x40 : 0) | (nalHeader & 0x1F));
                Array.Copy(data, position, Buffer, Payload + 2, chunk);

                yield return RtpHeader.Size + 2 + chunk;

                position += chunk;
                remaining -= chunk;
                first = false;
            }
        }
    }
}
