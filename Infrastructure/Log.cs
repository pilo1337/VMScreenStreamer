namespace VmScreenStreamer.Infrastructure;

public enum LogLevel
{
    /// <summary>Alles, auch Verbindungsdetails und Leistungswerte alle 10 s (zur Fehlersuche).</summary>
    Debug = 0,

    /// <summary>Wichtige Ereignisse: Start/Stopp, Client-Wiedergabe, URLs (Standard).</summary>
    Information = 1,

    /// <summary>Nur Warnungen und Fehler.</summary>
    Warning = 2,

    /// <summary>Nur Fehler.</summary>
    Error = 3
}

public static class Log
{
    private const long MaxFileBytes = 20L * 1024 * 1024; // Schutz vor vollaufenden Platten (pro Tag)

    private static readonly object Sync = new();

    private static string? _currentFile;
    private static long _currentFileBytes;

    /// <summary>Alles darunter wird nicht geschrieben. Wird aus settings.json ("LogLevel") gesetzt.</summary>
    public static LogLevel Level { get; set; } = LogLevel.Information;

    /// <summary>Standard: %LOCALAPPDATA%\VM Screen Streamer\Logs, bis <see cref="SetDirectory"/> aufgerufen wird.</summary>
    public static string LogDirectory { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VM Screen Streamer",
        "Logs");

    /// <summary>
    /// Legt den Ordner der Logdateien fest (z. B. "&lt;ConfigDirectory&gt;\Logs"), damit "Logordner öffnen" und
    /// die tatsächlich geschriebenen Logs übereinstimmen. Ältere Logs (&gt; 14 Tage) werden aufgeräumt.
    /// </summary>
    public static void SetDirectory(string directory)
    {
        lock (Sync)
        {
            LogDirectory = directory;
            _currentFile = null;

            try
            {
                Directory.CreateDirectory(directory);

                foreach (var file in Directory.EnumerateFiles(directory, "streamer-*.log"))
                {
                    if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-14))
                        File.Delete(file);
                }
            }
            catch
            {
                // Aufräumen ist nur Kür.
            }
        }
    }

    public static void Debug(string message) => Write(LogLevel.Debug, "DEBUG", message);

    public static void Info(string message) => Write(LogLevel.Information, "INFO ", message);

    public static void Warning(string message) => Write(LogLevel.Warning, "WARN ", message);

    public static void Error(string message) => Write(LogLevel.Error, "ERROR", message);

    private static void Write(LogLevel level, string tag, string message)
    {
        if (level < Level)
            return;

        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);

                var file = Path.Combine(LogDirectory, $"streamer-{DateTime.Now:yyyyMMdd}.log");

                if (file != _currentFile)
                {
                    _currentFile = file;
                    _currentFileBytes = File.Exists(file) ? new FileInfo(file).Length : 0;
                }

                if (_currentFileBytes > MaxFileBytes)
                    return;

                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {message}{Environment.NewLine}";

                File.AppendAllText(file, line);
                _currentFileBytes += line.Length;

                if (_currentFileBytes > MaxFileBytes)
                {
                    File.AppendAllText(file,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [WARN ] Logdatei hat 20 MB erreicht, weitere Einträge dieses Tages werden verworfen.{Environment.NewLine}");
                }
            }
            catch
            {
                // Ein nicht beschreibbarer Logordner darf niemals Aufnahme oder Stream stören.
            }
        }
    }
}
