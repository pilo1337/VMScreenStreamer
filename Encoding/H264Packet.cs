namespace VmScreenStreamer.Encoding;

/// <summary>
/// Ein kodiertes H.264-Paket im Annex-B-Format (Startcodes). SPS/PPS stehen vor jedem
/// Keyframe im Datenstrom. CaptureTicks ist der Aufnahmezeitpunkt des Bildes (Stopwatch-Ticks). <see cref="Data"/> ist nur während des Event-Aufrufs gültig –
/// wer die Daten behalten will, muss sie kopieren.
/// </summary>
public readonly record struct H264Packet(
    string ProfileName,
    string ProfilePath,
    ReadOnlyMemory<byte> Data,
    bool IsKeyFrame,
    long PtsMilliseconds,
    long CaptureTicks);
