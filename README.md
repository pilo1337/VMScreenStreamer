# VM Screen Streamer (VMSS)

Streamt den Desktop (Bild und Ton) einer Windows-Maschine per **RTSP/H.264**. Gedacht für VMs ohne Capture-Hardware:
alles läuft in einem einzigen Prozess (.NET 8, Windows Forms, Tray-Symbol) – kein ffmpeg.exe, kein MediaMTX, kein Dienst.

## Funktionen
- **Ein Stream pro Bildschirm:** `/desktop1`, `/desktop2` … plus `/roi` für einen frei wählbaren Bildausschnitt
  (ohne gespeicherten Ausschnitt zeigt `/roi` den ersten Bildschirm komplett).
- **Encoding nur bei Abruf:** Aufnahme und Encoder laufen erst, wenn ein Client den Stream öffnet (`StreamOnDemand`).
- **Desktop-Ton** (Standard-Wiedergabegerät, AAC), synchron zum Bild.
- **Aufnahme per GDI oder DXGI Desktop Duplication** (`CaptureMethod`), Erkennung unveränderter Bilder und Ruhemodus.
- **H.264 per FFmpeg** (in-process, FFmpeg.AutoGen): libx264 oder automatisch NVENC/QSV/AMF/Media Foundation.
- **RTSP-Server** mit UDP und TCP-interleaved, optionaler Anmeldung (Digest/Basic).
- **Tray-Menü:** Start/Stopp, URLs kopieren, ROI festlegen (Snipping-Tool-Stil), Einstellungen neu laden, Neustart.
- **Eine einzelne exe** (Single-File-Bundle, FFmpeg-DLLs optional eingebettet), Konfiguration in `settings.json` neben der exe.

## Streams
Mit `AutoStreams: true` (Standard) entstehen die Streams automatisch. Die Encoder-Einstellungen (Auflösung, Fps, Bitrate,
Preset …) kommen vom **ersten Profil** in `Profiles`, dessen `Path` ist das Präfix (`/desktop` → `/desktop1`, `/desktop2`).
Die Zahl ist die Windows-Nummer des Bildschirms (`\\.\DISPLAY2` = 2).

Adresse: `rtsp://<Rechnername>:8554/desktop1`, mit Anmeldung `rtsp://<Benutzer>:<Passwort>@<Rechnername>:8554/desktop1`
(Sonderzeichen prozentkodieren, z. B. `@` als `%40`). Abspielen z. B. mit `ffplay` oder VLC.

Mit `AutoStreams: false` gilt jedes Profil einzeln mit eigener `Source` (`selection`, `region`, `primary`, `DISPLAY2`);
Profile mit gleicher Quelle teilen sich eine Aufnahme (z. B. mehrere Qualitätsstufen).

## Konfiguration
Beim ersten Start entsteht die `settings.json` neben der exe, mit Erklärung zu jeder Option (JSON mit Kommentaren).
Eigene Kommentare werden bei jedem Start durch die Standard-Erklärungen ersetzt, die Werte bleiben erhalten.
Ist die Datei ungültig, wird sie als `settings.json.defekt` gesichert und mit Standardwerten weitergemacht.

Logs: Ordner `Logs` neben der exe (Umfang über `LogLevel`).

## Bauen
Voraussetzung: [.NET 8 SDK](https://dotnet.microsoft.com/download) (x64, Windows).

```
dotnet build
dotnet publish src/VMScreenStreamer -c Release -o publish
```

`publish` erzeugt eine einzelne `VM-Screen-Streamer.exe`.

### FFmpeg
Die nativen FFmpeg-DLLs sind **nicht** im Repo. Eine x64-Shared-Build von FFmpeg (avcodec, avutil, swscale, swresample) besorgen
und eine der Möglichkeiten nutzen:
1. DLLs vor dem Build in `src/VMScreenStreamer/ffmpeg/` legen – sie werden in die exe eingebettet.
2. DLLs im Ordner `ffmpeg` neben der exe ablegen.
3. `FfmpegDirectory` in der `settings.json` setzen.

Für `libx264` wird eine GPL-Build benötigt. Mit einer LGPL-Build fällt der Encoder automatisch auf NVENC/QSV/AMF/Media Foundation zurück.
Wer die exe samt FFmpeg-DLLs weitergibt, muss die Lizenz der verwendeten FFmpeg-Build beachten.

## Projektstruktur
```
VMScreenStreamer.sln
src/VMScreenStreamer/
  Audio/            Desktop-Ton (WASAPI Loopback)
  Capture/          GDI- und DXGI-Aufnahme, ROI-Auswahl, SharedFrame
  Encoding/         FFmpeg-Laufzeit, H.264- und AAC-Encoder
  Streaming/        Encoder-Pipeline, RTSP-Server, RTP-Packetizer, Authentifizierung
  Models/           StreamerSettings (settings.json)
  Infrastructure/   Logging
  Resources/        Icon
```

## Abhängigkeiten
- [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) 8.1.0
- [Vortice.Direct3D11](https://github.com/amerkoleci/Vortice.Windows) 3.8.3
- [NAudio.Wasapi](https://github.com/naudio/NAudio) 2.2.1
