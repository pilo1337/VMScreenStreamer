using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using VmScreenStreamer.Infrastructure;

namespace VmScreenStreamer.Models;

public sealed class StreamerSettings
{
    // ------------------------------------------------------------------
    // Allgemein
    // ------------------------------------------------------------------

    public int RtspPort { get; set; } = 8554;

    public string? RtspUsername { get; set; }

    public string? RtspPassword { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RtspAuthMode RtspAuthentication { get; set; } = RtspAuthMode.Digest;

    public bool AutoStartStreaming { get; set; } = false;

    public int AutoStartDelaySeconds { get; set; } = 0;

    public string? SelectedDisplayDeviceName { get; set; }

    public bool UseRegion { get; set; } = false;

    public CaptureRegion? Region { get; set; }

    // ------------------------------------------------------------------
    // Ton
    // ------------------------------------------------------------------

    public bool AudioEnabled { get; set; } = true;

    public int AudioBitrate { get; set; } = 128_000;

    public int AudioOffsetMs { get; set; } = 0;

    // ------------------------------------------------------------------
    // Leistung
    // ------------------------------------------------------------------

    public bool StreamOnDemand { get; set; } = true;

    public bool SkipUnchangedFrames { get; set; } = true;

    public int IdleFps { get; set; } = 5;

    public int EncoderThreads { get; set; } = 0;

    public string CaptureMethod { get; set; } = "Gdi";

    public int UdpPacingMbit { get; set; } = 50;

    // ------------------------------------------------------------------
    // Protokoll
    // ------------------------------------------------------------------

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LogLevel LogLevel { get; set; } = LogLevel.Information;

    // ------------------------------------------------------------------
    // Experten-Optionen: stehen nur in der Datei, wenn sie gesetzt sind
    // ------------------------------------------------------------------

    public string? FfmpegDirectory { get; set; }

    public bool WriteDebugFiles { get; set; } = false;

    // ------------------------------------------------------------------
    // Abgeleitet (nicht in der Datei): Alles liegt neben der exe.
    // ------------------------------------------------------------------

    [JsonIgnore]
    public string ConfigDirectory => AppContext.BaseDirectory;

    [JsonIgnore]
    public string SettingsPath => Path.Combine(ConfigDirectory, "settings.json");

    [JsonIgnore]
    public string StreamOutputDirectory => Path.Combine(ConfigDirectory, "Streams");

    // ------------------------------------------------------------------
    // Streams
    // ------------------------------------------------------------------

    public bool AutoStreams { get; set; } = true;

    public List<StreamProfile> Profiles { get; set; } =
    [
        new()
        {
            Name = "FullHD",
            Path = "/desktop",
            Width = 1920,
            Height = 1080,
            Fps = 15,
            Bitrate = 4_000_000,
            H264Profile = "main",
            Preset = "veryfast"
        }
    ];

    // ------------------------------------------------------------------
    // Laden / Speichern
    // ------------------------------------------------------------------

    public static StreamerSettings Load()
    {
        var settings = new StreamerSettings();
        var path = settings.SettingsPath;

        if (File.Exists(path))
        {
            try
            {
                settings =
                    JsonSerializer.Deserialize<StreamerSettings>(
                        File.ReadAllText(path),
                        ReadOptions) ?? settings;
            }
            catch (JsonException ex)
            {
                // Von Hand falsch bearbeitet: Datei sichern und mit Standardwerten weitermachen,
                // statt beim Start (womöglich unbeaufsichtigt) abzustürzen.
                var backup = path + ".defekt";
                File.Copy(path, backup, overwrite: true);

                Log.Error($"settings.json ist ungültig ({ex.Message}). Gesichert als '{backup}', Standardwerte werden verwendet.");
                settings = new StreamerSettings();
            }
        }

        settings.Normalize();

        Log.Level = settings.LogLevel;

        // Immer neu schreiben: So steht jede Option (auch neu hinzugekommene) mit Erklärung in der Datei.
        settings.Save();

        return settings;
    }

    /// <summary>
    /// Liest die settings.json erneut, ohne etwas zu verändern (kein Zurückschreiben, kein Zurücksetzen auf Standardwerte).
    /// Bei einer ungültigen oder nicht lesbaren Datei liefert sie false und eine verständliche Fehlermeldung;
    /// die laufenden Einstellungen bleiben dann unangetastet.
    /// </summary>
    public static bool TryLoad(out StreamerSettings? settings, out string? error)
    {
        settings = null;
        error = null;

        var path = new StreamerSettings().SettingsPath;

        try
        {
            var loaded = File.Exists(path)
                ? JsonSerializer.Deserialize<StreamerSettings>(File.ReadAllText(path), ReadOptions)
                : new StreamerSettings();

            if (loaded == null)
            {
                error = "Die settings.json ist leer.";
                return false;
            }

            loaded.Normalize();
            settings = loaded;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Die settings.json ist ungültig (Zeile {(ex.LineNumber ?? 0) + 1}): {ex.Message}";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Die settings.json kann nicht gelesen werden: {ex.Message}";
            return false;
        }
    }

    /// <summary>Übernimmt alle Einstellungen aus <paramref name="other"/> in diese Instanz (andere Objekte halten sie als Referenz).</summary>
    public void CopyFrom(StreamerSettings other)
    {
        foreach (var property in typeof(StreamerSettings).GetProperties())
        {
            if (property.CanRead && property.GetSetMethod() != null)
                property.SetValue(this, property.GetValue(other));
        }
    }

    /// <summary>Korrigiert unbrauchbare Werte (z. B. von Hand falsch eingetragen) auf sinnvolle Standards.</summary>
    private void Normalize()
    {
        if (Profiles.Count == 0)
            Profiles = new StreamerSettings().Profiles;

        if (Region is { Width: < 16 } or { Height: < 16 })
            Region = null;

        if (Region == null)
            UseRegion = false;
    }

    public void Save()
    {
        try
        {
            var path = SettingsPath;
            var text = BuildFileText();

            // Nur schreiben, wenn sich etwas geändert hat (schont Zeitstempel und Datenträger).
            if (!File.Exists(path) || File.ReadAllText(path) != text)
                File.WriteAllText(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Schreibgeschützt o. Ä.: Das Programm läuft mit den geladenen Werten weiter.
            Log.Error($"settings.json konnte nicht gespeichert werden: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Dateiformat: JSON mit Kommentaren (JSONC). Eigene Kommentare werden bei jedem Start durch die
    // Standard-Erklärungen ersetzt; die Werte bleiben erhalten.
    // ------------------------------------------------------------------

    private string BuildFileText()
    {
        var blocks = new List<string>();
        string? pendingSection = null;

        void Section(string title) => pendingSection = title;

        void Add(string comment, string name, object? value)
        {
            var sb = new StringBuilder();

            if (pendingSection != null)
            {
                sb.Append("  // ").Append(new string('=', 3)).Append(' ').Append(pendingSection).Append(' ')
                  .Append(new string('=', 3)).Append('\n');
                pendingSection = null;
            }

            foreach (var line in comment.Split('\n'))
                sb.Append("  // ").Append(line.TrimEnd()).Append('\n');

            sb.Append("  \"").Append(name).Append("\": ").Append(value is RawJson raw ? raw.Text : JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), WriteOptions));
            blocks.Add(sb.ToString());
        }

        Section("Allgemein");
        Add("Port des RTSP-Servers. Die Stream-Adresse lautet rtsp://<Rechnername>:<Port><Pfad des Profils>.",
            nameof(RtspPort), RtspPort);
        Add("Passwortschutz für den RTSP-Stream: Sind Benutzername und Passwort gesetzt, müssen sich Clients anmelden.\n" +
            "Beide leer (null oder \"\") = kein Schutz. Adresse dann: rtsp://<Benutzer>:<Passwort>@<Rechner>:<Port><Pfad>\n" +
            "(Sonderzeichen in Benutzer/Passwort in der Adresse prozentkodieren, z. B. @ als %40).",
            nameof(RtspUsername), RtspUsername);
        Add("Passwort im Klartext - deshalb die settings.json nur für berechtigte Benutzer lesbar machen.",
            nameof(RtspPassword), RtspPassword);
        Add("Anmeldeverfahren: \"Digest\" (Standard, das Passwort wird nicht im Klartext übertragen) oder \"Basic\"\n" +
            "(nur wenn ein Client Digest nicht kann). Das Video selbst wird in beiden Fällen unverschlüsselt übertragen.",
            nameof(RtspAuthentication), RtspAuthentication.ToString());
        Add("true = Das Streaming startet automatisch beim Programmstart.",
            nameof(AutoStartStreaming), AutoStartStreaming);
        Add("Wartezeit vor dem Autostart in Sekunden (z. B. bis Netzwerk und Audiogerät nach dem Windows-Login bereit sind).",
            nameof(AutoStartDelaySeconds), AutoStartDelaySeconds);
        Add("Aufzunehmender Bildschirm, z. B. \"\\\\.\\DISPLAY1\". null = Hauptbildschirm. Wird über das Tray-Menü gesetzt.",
            nameof(SelectedDisplayDeviceName), SelectedDisplayDeviceName);
        Add("true = Nur den gespeicherten Bildausschnitt (Region) streamen statt des ganzen Bildschirms. Wird über das Tray-Menü gesetzt.",
            nameof(UseRegion), UseRegion);
        Add("Gespeicherter Bildausschnitt: Bildschirm und Rechteck (X, Y, Width, Height in Pixeln, relativ zur linken oberen Ecke\n" +
            "des Bildschirms). Wird über das Tray-Menü (\"Bereich festlegen\") gesetzt. null = keiner gespeichert.",
            nameof(Region),
            Region == null ? null : new RawJson(JsonSerializer.Serialize(Region, CompactOptions)));

        Section("Ton (Desktop-Ton des Standard-Wiedergabegeräts)");
        Add("true = Ton mitstreamen.", nameof(AudioEnabled), AudioEnabled);
        Add("AAC-Bitrate in bit/s (128000 = 128 kbit/s).", nameof(AudioBitrate), AudioBitrate);
        Add("Feinabgleich Bild/Ton in Millisekunden. Positiv = Ton kommt später, negativ = früher.",
            nameof(AudioOffsetMs), AudioOffsetMs);

        Section("Leistung");
        Add("true = Aufnahme und Encoder laufen nur, solange mindestens ein Client zuschaut. Spart CPU.",
            nameof(StreamOnDemand), StreamOnDemand);
        Add("true = Unveränderte Bildschirminhalte erkennen und nicht erneut umrechnen. Spart CPU bei ruhendem Bild.",
            nameof(SkipUnchangedFrames), SkipUnchangedFrames);
        Add("Aufnahmerate, auf die bei länger ruhendem Bildschirm gesenkt wird (0 = nie senken).",
            nameof(IdleFps), IdleFps);
        Add("Threads pro Encoder. 0 = automatisch.", nameof(EncoderThreads), EncoderThreads);
        Add("Aufnahmeverfahren: \"Gdi\" (Standard) oder \"Dxgi\" (DXGI Desktop Duplication, meist deutlich sparsamer; fällt bei\n" +
            "Problemen automatisch auf GDI zurück). Welches Verfahren aktiv ist, steht im Log.",
            nameof(CaptureMethod), CaptureMethod);

        Section("Protokoll");
        Add("Umfang der Logdatei (Ordner \"Logs\" neben der exe): Debug, Information, Warning oder Error.\n" +
            "Im Normalbetrieb \"Information\"; \"Debug\" nur zur Fehlersuche.",
            nameof(LogLevel), LogLevel.ToString());

        if (!string.IsNullOrWhiteSpace(FfmpegDirectory))
        {
            Section("Experten");
            Add("Ordner mit eigenen FFmpeg-DLLs. Ohne Angabe werden die in die exe eingebetteten verwendet.",
                nameof(FfmpegDirectory), FfmpegDirectory);
        }

        if (WriteDebugFiles)
        {
            Add("true = zusätzlich rohe H.264-Dateien je Profil in den Ordner \"Streams\" schreiben (nur zum Testen).",
                nameof(WriteDebugFiles), WriteDebugFiles);
        }

        Section("Streams");
        Add("true = Für jeden vorhandenen Bildschirm entsteht automatisch ein Stream (<Path des ersten Profils>1, <Path>2 … , mit dem Standard-Path\n" +
            "also /desktop1, /desktop2 …; die Zahl ist die Windows-Nummer des Bildschirms, \\\\.\\DISPLAY2 = 2) und zusätzlich /roi für den\n" +
            "gespeicherten Bildausschnitt (Tray: \"ROI-Bereich\"). Ist kein Ausschnitt gespeichert, zeigt /roi den ersten Bildschirm komplett.\n" +
            "Alle Encoder-Einstellungen (Auflösung, Fps, Bitrate …) kommen vom ERSTEN Profil unten; weitere Profile werden dann ignoriert.\n" +
            "false = Es gelten genau die Profile unten, jedes mit seiner Source.",
            nameof(AutoStreams), AutoStreams);
        Add("Profile (ein Eintrag = ein RTSP-Pfad mit eigenem Encoder; bei AutoStreams=true nur als Vorlage). Name: frei wählbar. Path: Teil der URL. Width/Height: größtmögliche Auflösung (Seitenverhältnis bleibt erhalten).\n" +
            "Fps: Bildrate. Bitrate: Videobitrate in bit/s. H264Profile: baseline, main oder high.\n" +
            "Preset: x264-Geschwindigkeit (ultrafast, superfast, veryfast, faster, fast, medium …) – schneller = weniger CPU, mehr Bitrate.\n" +
            "KeyFrameIntervalSeconds: Abstand der Keyframes. Encoder: \"auto\" oder z. B. \"libx264\", \"h264_nvenc\".\n" +
            "Source (nur bei AutoStreams=false): Was der Stream zeigt. \"selection\" (Standard) = die Auswahl aus dem Tray-Menü (Bildschirm oder Bereich),\n" +
            "\"region\" = der gespeicherte Bildausschnitt, \"primary\" = Hauptbildschirm, \"DISPLAY2\" (oder nur \"2\") = ein bestimmter Bildschirm.\n" +
            "Mehrere Streams mit gleicher Source teilen sich eine Aufnahme (Qualitätsstufen); jeder Pfad (Path) darf nur einmal vorkommen.",
            nameof(Profiles), new RawJson(BuildProfilesJson()));

        var text = new StringBuilder();
        text.Append("{\n");

        for (var i = 0; i < blocks.Count; i++)
        {
            text.Append(blocks[i]);
            text.Append(i < blocks.Count - 1 ? ",\n\n" : "\n");
        }

        text.Append("}\n");
        return text.ToString();
    }

    private string BuildProfilesJson()
    {
        var items = Profiles.Select(profile =>
        {
            var json = JsonSerializer.Serialize(profile, WriteOptions);
            return string.Join('\n', json.Split('\n').Select(line => "    " + line.TrimEnd('\r')));
        });

        return "[\n" + string.Join(",\n", items) + "\n  ]";
    }

    /// <summary>Bereits fertig formatierter JSON-Text, der unverändert eingesetzt wird.</summary>
    private sealed record RawJson(string Text);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // Umlaute bleiben lesbar
    };
}

public enum RtspAuthMode
{
    Digest,
    Basic
}

/// <summary>Ein Ausschnitt eines Bildschirms (Pixel, relativ zur linken oberen Ecke des Bildschirms).</summary>
public sealed class CaptureRegion
{
    public string DisplayDeviceName { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class StreamProfile
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    // Bildquelle: "selection" (Auswahl aus dem Tray-Menü), "region" (gespeicherter Bildausschnitt),
    // "primary" (Hauptbildschirm) oder ein Bildschirm: "DISPLAY2", "\\\\.\\DISPLAY2" oder nur "2".
    public string Source { get; set; } = "selection";

    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public int Bitrate { get; set; }

    // H.264-Profil: "baseline", "main" oder "high".
    public string H264Profile { get; set; } = "high";

    // Encoder-Geschwindigkeit (libx264: ultrafast ... veryslow).
    public string Preset { get; set; } = "veryfast";

    // Abstand der Keyframes (IDR) in Sekunden.
    public int KeyFrameIntervalSeconds { get; set; } = 2;

    // "auto" (libx264 -> NVENC -> QSV -> AMF -> Media Foundation) oder ein konkreter FFmpeg-Encodername.
    public string Encoder { get; set; } = "auto";
}
