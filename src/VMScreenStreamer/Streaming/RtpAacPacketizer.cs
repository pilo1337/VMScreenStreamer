namespace VmScreenStreamer.Streaming;

/// <summary>
/// AAC nach RFC 3640 (mpeg4-generic, mode=AAC-hbr): pro RTP-Paket genau ein AAC-Frame mit
/// AU-Header-Abschnitt (16 Bit Längenfeld + 13 Bit Größe + 3 Bit Index).
/// </summary>
internal sealed class RtpAacPacketizer : IRtpPacketizer
{
    public const int PayloadType = 97;
    private const int MaxFrame = 8192;
    private const int Payload = RtpHeader.Offset + RtpHeader.Size;

    private ushort _sequence = (ushort)Random.Shared.Next(0, ushort.MaxValue);
    private readonly uint _ssrc = (uint)Random.Shared.NextInt64(1, uint.MaxValue);

    public byte[] Buffer { get; } = new byte[Payload + 4 + MaxFrame];

    public uint Ssrc => _ssrc;

    public IEnumerable<int> Packetize(AccessUnit unit, uint timestamp)
    {
        var size = unit.Data.Length;

        if (size == 0 || size > MaxFrame - 1)
            yield break; // 13-Bit-Größenfeld erlaubt max. 8191 Byte; AAC-Frames sind deutlich kleiner

        RtpHeader.Write(Buffer, PayloadType, marker: true, _sequence++, timestamp, _ssrc);

        Buffer[Payload + 0] = 0x00; // AU-headers-length = 16 Bit (ein Header)
        Buffer[Payload + 1] = 0x10;
        Buffer[Payload + 2] = (byte)(size >> 5);          // obere 8 von 13 Größenbits
        Buffer[Payload + 3] = (byte)((size & 0x1F) << 3); // untere 5 Bits + 3 Bit Index (0)

        Array.Copy(unit.Data, 0, Buffer, Payload + 4, size);

        yield return RtpHeader.Size + 4 + size;
    }
}
