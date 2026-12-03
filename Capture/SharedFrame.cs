using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace VmScreenStreamer.Capture;

/// <summary>
/// Ein aufgenommenes BGRA-Bild (32 bpp, ohne Zeilenpadding), das von mehreren Encodern
/// gleichzeitig gelesen werden kann. Referenzgezählt: Wer das Bild behalten will, ruft
/// <see cref="AddRef"/>, wer fertig ist, ruft <see cref="Release"/>. Beim letzten Release
/// geht der Puffer zurück in den Pool.
///
/// Die Puffer liegen im Pinned Object Heap (dauerhaft fixiert). Dadurch kann GDI direkt in den Puffer
/// zeichnen (<see cref="Pointer"/>) – ohne Zwischen-Bitmap und ohne zweite Kopie pro Bild – und es
/// entstehen keine 8-MB-Allokationen pro Bild mehr, die den Garbage Collector dauernd beschäftigen.
/// </summary>
public sealed class SharedFrame
{
    // Ein Pool je Puffergröße: Bei mehreren Bildschirmen (oder Bildausschnitten) unterschiedlicher Größe
    // würden sich sonst die Aufnahmen gegenseitig die Puffer wegnehmen und verwerfen.
    private static readonly ConcurrentDictionary<int, ConcurrentBag<byte[]>> Pools = new();
    private const int MaxPooledBuffersPerSize = 8;
    private const int MaxPoolSizes = 8;

    private int _refCount = 1; // Referenz des Erzeugers

    public byte[] Buffer { get; }

    /// <summary>Anfang des (fixierten) Puffers, zum direkten Beschreiben durch GDI.</summary>
    public IntPtr Pointer { get; }

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;

    /// <summary>Aufnahmezeitpunkt (Stopwatch-Ticks); wird nach dem Zeichnen gesetzt.</summary>
    public long TimestampTicks { get; set; } = Stopwatch.GetTimestamp();

    /// <summary>true, wenn der Bildinhalt exakt dem vorherigen Bild entspricht.</summary>
    public bool Unchanged { get; set; }

    /// <summary>
    /// Nummer des Bildinhalts: bleibt gleich, solange sich der Bildschirm nicht ändert, und zählt bei jeder
    /// Änderung hoch. Encoder erkennen daran, ob sie das Bild neu umrechnen müssen.
    /// </summary>
    public long ContentId { get; set; }

    private SharedFrame(int width, int height)
    {
        Width = width;
        Height = height;

        var size = width * height * 4;
        byte[]? buffer = null;

        if (Pools.TryGetValue(size, out var bag))
            bag.TryTake(out buffer);

        Buffer = buffer ?? GC.AllocateUninitializedArray<byte>(size, pinned: true);
        Pointer = Marshal.UnsafeAddrOfPinnedArrayElement(Buffer, 0);
    }

    /// <summary>Holt ein Bild (Inhalt undefiniert) zum direkten Beschreiben.</summary>
    public static SharedFrame Rent(int width, int height) => new(width, height);

    public static SharedFrame FromBitmap(Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;

        var data = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        try
        {
            var frame = new SharedFrame(width, height);
            var rowBytes = width * 4;

            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, frame.Buffer, 0, rowBytes * height);
            }
            else
            {
                for (var y = 0; y < height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, frame.Buffer, y * rowBytes, rowBytes);
            }

            return frame;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>Unabhängige Kopie (eigener Puffer, eigene Referenz) mit neuem Zeitstempel und gleicher Inhalts-Nummer.</summary>
    public SharedFrame CopyOf()
    {
        var copy = new SharedFrame(Width, Height);
        var size = Width * Height * 4;

        Buffer.AsSpan(0, size).CopyTo(copy.Buffer);
        copy.ContentId = ContentId;

        return copy;
    }

    public void AddRef() => Interlocked.Increment(ref _refCount);

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) != 0)
            return;

        var size = Buffer.Length;

        // Viele verschiedene Größen (z. B. mehrfach neu gewählter Bildausschnitt): alte Pools verwerfen.
        if (Pools.Count > MaxPoolSizes)
        {
            foreach (var key in Pools.Keys)
            {
                if (key != size)
                    Pools.TryRemove(key, out _);
            }
        }

        var pool = Pools.GetOrAdd(size, _ => new ConcurrentBag<byte[]>());

        if (pool.Count < MaxPooledBuffersPerSize)
            pool.Add(Buffer);
    }
}
