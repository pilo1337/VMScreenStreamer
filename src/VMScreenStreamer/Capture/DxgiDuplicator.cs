using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace VmScreenStreamer.Capture;

/// <summary>Die Duplication ist ungültig geworden (Auflösungswechsel, Sitzungswechsel, gesperrter Desktop) und muss neu aufgebaut werden.</summary>
internal sealed class DxgiAccessLostException : Exception
{
    public DxgiAccessLostException() : base("DXGI-Zugriff verloren.")
    {
    }
}

/// <summary>
/// Desktop-Aufnahme über die DXGI Desktop Duplication API. Anders als bei GDI liefert Windows hier das fertige
/// Desktopbild direkt aus dem Compositor und meldet selbst, ob sich seit dem letzten Bild etwas geändert hat:
/// Bei ruhendem Bildschirm kostet ein Aufruf praktisch nichts, und der Desktop Window Manager muss nicht für
/// jede Aufnahme eine eigene Kopie erzeugen.
///
/// Der Mauszeiger ist (wie bei GDI) nicht im Bild enthalten; reine Mausbewegungen zählen nicht als Änderung.
/// </summary>
internal sealed class DxgiDuplicator : IDisposable
{
    // HRESULTs der DXGI-Fehler, die hier gezielt behandelt werden.
    private const int ErrorWaitTimeout = unchecked((int)0x887A0027);   // DXGI_ERROR_WAIT_TIMEOUT: keine neue Aufnahme
    private const int ErrorAccessLost = unchecked((int)0x887A0026);    // DXGI_ERROR_ACCESS_LOST

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;

    private readonly int _outputWidth;
    private readonly int _outputHeight;
    private readonly int _cropX;
    private readonly int _cropY;

    private SharedFrame? _last;

    /// <summary>Breite/Höhe der gelieferten Bilder (Bildausschnitt oder ganzer Bildschirm).</summary>
    public int Width { get; }
    public int Height { get; }

    /// <summary>Beschreibung für das Log: Grafikkarte, Ausgabe, Auflösung.</summary>
    public string Description { get; }

    private DxgiDuplicator(
        ID3D11Device device,
        ID3D11DeviceContext context,
        IDXGIOutputDuplication duplication,
        ID3D11Texture2D staging,
        int outputWidth,
        int outputHeight,
        int cropX,
        int cropY,
        int width,
        int height,
        string description)
    {
        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        _cropX = cropX;
        _cropY = cropY;
        _device = device;
        _context = context;
        _duplication = duplication;
        _staging = staging;
        Width = width;
        Height = height;
        Description = description;
    }

    /// <summary>
    /// Baut die Duplication für den Bildschirm mit dem angegebenen Gerätenamen auf (z. B. "\\.\DISPLAY1").
    /// Wirft eine Exception, wenn das auf dieser Maschine nicht möglich ist; der Aufrufer fällt dann auf GDI zurück.
    /// </summary>
    public static DxgiDuplicator Create(string? deviceName, System.Drawing.Rectangle? region = null)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        IDXGIAdapter1? chosenAdapter = null;
        IDXGIOutput? chosenOutput = null;

        try
        {
            for (uint a = 0; chosenOutput == null && factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
            {
                var adapterUsed = false;

                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                {
                    var matches = string.IsNullOrEmpty(deviceName) ||
                                  string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase);

                    if (matches && chosenOutput == null)
                    {
                        chosenOutput = output;
                        chosenAdapter = adapter;
                        adapterUsed = true;
                    }
                    else
                    {
                        output.Dispose();
                    }
                }

                if (!adapterUsed)
                    adapter.Dispose();
            }

            if (chosenAdapter == null || chosenOutput == null)
                throw new InvalidOperationException($"Keine DXGI-Ausgabe für '{deviceName ?? "Hauptbildschirm"}' gefunden.");

            var featureLevels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            };

            D3D11.D3D11CreateDevice(
                chosenAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                featureLevels,
                out ID3D11Device device,
                out _,
                out ID3D11DeviceContext context).CheckError();

            try
            {
                using var output1 = chosenOutput.QueryInterface<IDXGIOutput1>();
                var duplication = output1.DuplicateOutput(device);

                var mode = duplication.Description.ModeDescription;
                var outputWidth = (int)mode.Width;
                var outputHeight = (int)mode.Height;

                // Bildausschnitt auf die Ausgabe begrenzen; ungültig/zu klein = ganzer Bildschirm.
                var crop = new System.Drawing.Rectangle(0, 0, outputWidth, outputHeight);

                if (region.HasValue)
                {
                    var clipped = System.Drawing.Rectangle.Intersect(region.Value, crop);

                    if (clipped.Width >= 16 && clipped.Height >= 16)
                        crop = clipped;
                }

                var width = crop.Width;
                var height = crop.Height;

                // Nur das übliche 32-Bit-BGRA-Format wird direkt übernommen (kein HDR/10-Bit).
                if (mode.Format != Format.B8G8R8A8_UNorm)
                {
                    duplication.Dispose();
                    throw new NotSupportedException($"Nicht unterstütztes Desktop-Format {mode.Format}.");
                }

                // Staging-Textur: vom Grafiktreiber in den Arbeitsspeicher kopierte, lesbare Fassung des Desktops.
                var staging = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)outputWidth,   // die Staging-Textur muss so groß sein wie der ganze Desktop (CopyResource)
                    Height = (uint)outputHeight,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None
                });

                var description =
                    $"{chosenAdapter.Description1.Description}, {chosenOutput.Description.DeviceName}, {outputWidth}x{outputHeight}" +
                    (width != outputWidth || height != outputHeight
                        ? $", Bildausschnitt {width}x{height} ab ({crop.X},{crop.Y})"
                        : "");

                return new DxgiDuplicator(
                    device, context, duplication, staging,
                    outputWidth, outputHeight, crop.X, crop.Y, width, height, description);
            }
            catch
            {
                context.Dispose();
                device.Dispose();
                throw;
            }
        }
        finally
        {
            chosenOutput?.Dispose();
            chosenAdapter?.Dispose();
        }
    }

    /// <summary>
    /// Holt das nächste Bild, falls sich der Desktop geändert hat.
    /// true = neues Bild in <paramref name="frame"/> (Aufrufer besitzt eine Referenz);
    /// false = unverändert (<paramref name="frame"/> ist null).
    /// </summary>
    public bool TryGrab(out SharedFrame? frame)
    {
        frame = null;

        var result = _duplication.AcquireNextFrame(0, out OutduplFrameInfo info, out IDXGIResource? resource);

        if (result.Code == ErrorWaitTimeout)
            return false; // nichts Neues

        if (result.Code == ErrorAccessLost)
            throw new DxgiAccessLostException();

        result.CheckError();

        try
        {
            // Nur der Mauszeiger hat sich bewegt: Das Desktopbild selbst ist unverändert.
            if (info.LastPresentTime == 0)
                return false;

            using var texture = resource!.QueryInterface<ID3D11Texture2D>();
            _context.CopyResource(_staging, texture);
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }

        var target = SharedFrame.Rent(Width, Height);

        try
        {
            var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);

            try
            {
                var rowBytes = Width * 4;
                var pitch = (int)mapped.RowPitch;

                // Nur den Ausschnitt zeilenweise aus der gemappten Textur übernehmen.
                var source = mapped.DataPointer + _cropY * pitch + _cropX * 4;

                if (pitch == rowBytes)
                {
                    Marshal.Copy(source, target.Buffer, 0, rowBytes * Height);
                }
                else
                {
                    for (var y = 0; y < Height; y++)
                        Marshal.Copy(source + y * pitch, target.Buffer, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                _context.Unmap(_staging, 0);
            }

            target.TimestampTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        catch
        {
            target.Release();
            throw;
        }

        // Für spätere "unverändert"-Ticks merken.
        _last?.Release();
        target.AddRef();
        _last = target;

        frame = target;
        return true;
    }

    /// <summary>Kopie des zuletzt gelieferten Bildes (für Ticks ohne Änderung) oder null, wenn es noch keines gab.</summary>
    public SharedFrame? CopyOfLast() => _last?.CopyOf();

    public void Dispose()
    {
        _last?.Release();
        _last = null;

        _staging.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
