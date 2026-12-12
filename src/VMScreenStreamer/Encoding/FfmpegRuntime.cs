using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FFmpeg.AutoGen;
using FFmpeg.AutoGen.Native;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Encoding;

/// <summary>
/// Lädt die nativen FFmpeg-DLLs einmalig in den Prozess. Suchreihenfolge:
/// 1. FfmpegDirectory aus settings.json, 2. "ffmpeg" neben der exe, 3. der Programmordner selbst,
/// 4. die in die exe eingebetteten DLLs (werden beim ersten Start in einen Cache-Ordner entpackt).
/// So kann ein Bundle aus einer einzigen exe bestehen und sich trotzdem durch eine externe Build übersteuern lassen.
/// </summary>
public static class FfmpegRuntime
{
    private const string ResourcePrefix = "ffmpeg/";

    private static readonly object Sync = new();
    private static bool _initialized;

    public static void EnsureInitialized(string? configuredDirectory)
    {
        lock (Sync)
        {
            if (_initialized)
                return;

            var directory = Locate(configuredDirectory)
                ?? throw new FileNotFoundException(
                    "Keine FFmpeg-Shared-DLLs gefunden (avcodec-*.dll, avutil-*.dll, swresample-*.dll, swscale-*.dll). " +
                    "Entweder beim Bauen in die exe einbetten (Ordner 'ffmpeg' im Projekt), nach '<Programmordner>\\ffmpeg' " +
                    "legen oder FfmpegDirectory in settings.json setzen.");

            // Abhängige DLLs (avutil, swscale, ...) müssen über den Suchpfad gefunden werden.
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + path);

            ffmpeg.RootPath = directory;
            DynamicallyLoadedBindings.Initialize();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);

            Log.Info($"FFmpeg geladen aus '{directory}', Version {ffmpeg.av_version_info()}.");
            _initialized = true;
        }
    }

    private static string? Locate(string? configuredDirectory)
    {
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
            candidates.Add(configuredDirectory);

        candidates.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
        candidates.Add(AppContext.BaseDirectory);

        var external = candidates.FirstOrDefault(HasFfmpeg);

        if (external != null)
            return external;

        try
        {
            var extracted = ExtractEmbedded();

            if (extracted != null && HasFfmpeg(extracted))
                return extracted;
        }
        catch (Exception ex)
        {
            Log.Error($"Eingebettete FFmpeg-DLLs konnten nicht entpackt werden: {ex}");
        }

        return null;
    }

    private static bool HasFfmpeg(string directory) =>
        Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory, "avcodec*.dll").Any();

    /// <summary>
    /// Entpackt die als Ressource eingebetteten DLLs nach %LOCALAPPDATA%\VM Screen Streamer\ffmpeg-&lt;Kennung&gt;.
    /// Die Kennung hängt von Namen und Größen der DLLs ab: Dieselbe exe entpackt nur einmal, eine exe mit anderen
    /// DLLs bekommt einen frischen Ordner, und veraltete Ordner werden aufgeräumt.
    /// </summary>
    private static string? ExtractEmbedded()
    {
        var assembly = Assembly.GetExecutingAssembly();

        var names = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0)
            return null;

        var fingerprint = new StringBuilder();

        foreach (var name in names)
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            fingerprint.Append(name).Append(':').Append(stream.Length).Append(';');
        }

        var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fingerprint.ToString())))[..12];

        var root = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VM Screen Streamer");

        var target = System.IO.Path.Combine(root, "ffmpeg-" + id);
        Directory.CreateDirectory(target);

        foreach (var name in names)
        {
            var fileName = name[ResourcePrefix.Length..];
            var targetFile = System.IO.Path.Combine(target, fileName);

            using var stream = assembly.GetManifestResourceStream(name)!;

            if (File.Exists(targetFile) && new FileInfo(targetFile).Length == stream.Length)
                continue; // bereits entpackt

            // Erst in eine temporäre Datei, dann umbenennen: Ein abgebrochener Start hinterlässt keine halbe DLL.
            var temp = targetFile + "." + Environment.ProcessId + ".tmp";

            using (var output = File.Create(temp))
                stream.CopyTo(output);

            File.Move(temp, targetFile, overwrite: true);
            Log.Info($"FFmpeg-DLL entpackt: {fileName}");
        }

        CleanUpOldExtractions(root, target);
        return target;
    }

    private static void CleanUpOldExtractions(string root, string current)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "ffmpeg-*"))
        {
            if (string.Equals(directory, current, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // In Benutzung (zweite Instanz) oder gesperrt – beim nächsten Start erneut versuchen.
            }
        }
    }
}