# VM Screen Streamer – Foundation
 
Clean .NET 8 Windows Forms foundation. All components are intended to run inside this one process. No ffmpeg.exe, MediaMTX, Windows service, or helper process.
 
## NuGet dependencies
- Vortice.Direct3D11 3.8.3: Direct3D 11 / DXGI interop.
- FFmpeg.AutoGen 8.1.0: managed bindings to FFmpeg's native C API.
 
FFmpeg.AutoGen does NOT contain the native FFmpeg DLLs. Before enabling encoding, deploy a compatible x64 shared FFmpeg build (at minimum avcodec, avformat, avutil, swscale and avdevice) beside the app or in a private native-library folder. Verify the exact build's license and notices; select an LGPL-compatible build if that is the intended distribution model. Avoid unofficial DLL download sites.
 
## Capture plan
GDI CopyFromScreen is included as a smoke-test fallback. DXGI Desktop Duplication is isolated behind IDesktopCapture; the previous experimental implementation is intentionally not copied because its resulting PNG was not validated. The new DXGI backend will be implemented with explicit pixel-format handling, alpha normalization, access-lost recovery, output selection and cursor handling.
 
Microsoft describes Desktop Duplication as an API intended for desktop sharing and remote access. Frames are made available in GPU memory; GPU acceleration is optional for subsequent processing.
 
## Build
Install the .NET 8 SDK x64:
`dotnet restore`
`dotnet build`
`dotnet run`
 
## Data
Config: %LOCALAPPDATA%\VM Screen Streamer\settings.json
Logs: %LOCALAPPDATA%\VM Screen Streamer\Logs
Captures: %LOCALAPPDATA%\VM Screen Streamer\Captures
 
## Default profiles
- FullHD: 1920x1080, 15 FPS, 4 Mbps, /desktop
- LowBandwidth: 1280x720, 10 FPS, 1.5 Mbps, /desktop-low
- HighQuality: 1920x1080, 30 FPS, 8 Mbps, /desktop-high
 
## H.264-Encoding (neu)
Tray-Menü: "H.264-Encoder starten" startet pro Profil einen eigenen Encoder (eigener Thread, FFmpeg.AutoGen in-process).
Capture läuft einmal mit der höchsten Profil-FPS und verteilt jedes Bild referenzgezählt (ohne Kopie) an alle Encoder.
Ausgabe vorerst als rohe H.264-Datei (Annex B) je Profil in `%LOCALAPPDATA%\VM Screen Streamer\Streams`, abspielbar mit `ffplay <datei>.h264`.
Die Pakete stehen als `IFfmpegEncoder.PacketReady` bereit – daran hängt später der RTSP-Server.
 
Native FFmpeg-DLLs: `ffmpeg\` neben der exe (oder `FfmpegDirectory` in settings.json). Für `libx264` wird eine GPL-Build benötigt;
mit einer LGPL-Build fällt der Encoder automatisch auf NVENC/QSV/AMF/Media Foundation zurück.
 
Profilfelder (settings.json): Width/Height (maximaler Rahmen, Seitenverhältnis bleibt erhalten, kein Hochskalieren), Fps, Bitrate,
H264Profile (baseline/main/high), Preset, KeyFrameIntervalSeconds, Encoder ("auto" oder z. B. "h264_nvenc").
Eine bereits vorhandene settings.json wird nicht überschrieben – neue Felder erhalten Standardwerte; H264Profile dort ggf. von Hand setzen.
 
No RTSP server is implemented yet.
 
## Automatische Streams (Mehrere Bildschirme)
`AutoStreams` (Standard: true): Pro Bildschirm entsteht ein Stream `/desktop1`, `/desktop2` … (Nummer = Windows-Nummer, `\\.\DISPLAY2` = 2)
plus `/roi` für den gespeicherten Bildausschnitt (Tray: "ROI-Bereich"). Ohne gespeicherten Ausschnitt zeigt `/roi` den ersten Bildschirm komplett.
Encoder-Parameter kommen vom ersten Profil der settings.json (Vorlage, dessen `Path` ist das Präfix). Pro Bildschirm läuft eine Aufnahme,
der ROI wird daraus ausgeschnitten. Encoder und Aufnahme laufen nur, solange ein Client den Stream abruft (`StreamOnDemand`).
`AutoStreams=false`: manueller Betrieb, jedes Profil mit eigener `Source` (selection, region, primary, DISPLAYn).
 
 