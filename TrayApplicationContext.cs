using System.Diagnostics;
using System.Drawing;

using VmScreenStreamer.Capture;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;
using VmScreenStreamer.Streaming;

namespace VmScreenStreamer;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _screenMenu;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem _copyUrlsItem;

    private readonly StreamerSettings _settings;
    private readonly GdiDesktopCapture _capture;
    private readonly EncoderPipeline _pipeline;
   private readonly CaptureSelectionMenu _selectionMenu;

    private bool _busy; // Start oder Stopp läuft gerade

    public TrayApplicationContext()
    {
        _settings = StreamerSettings.Load();

        _capture = new GdiDesktopCapture(_settings.SelectedDisplayDeviceName);
        _pipeline = new EncoderPipeline(_capture, _settings);
        
        Log.SetDirectory(Path.Combine(_settings.ConfigDirectory, "Logs"));

        var menu = new ContextMenuStrip();

        _status = new ToolStripMenuItem("Bereit – Streaming gestoppt")
        {
            Enabled = false
        };
        menu.Items.Add(_status);

        menu.Items.Add(new ToolStripSeparator());

        _startItem = new ToolStripMenuItem("Streaming starten");
        _startItem.Click += async (_, _) => await StartStreamingAsync(interactive: true);
        menu.Items.Add(_startItem);

        _stopItem = new ToolStripMenuItem("Streaming stoppen");
        _stopItem.Click += async (_, _) => await StopStreamingAsync();
        menu.Items.Add(_stopItem);

        _copyUrlsItem = new ToolStripMenuItem("RTSP-URLs kopieren");
        _copyUrlsItem.Click += (_, _) =>
        {
            if (_pipeline.RtspUrls.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, _pipeline.RtspUrls));
        };
        menu.Items.Add(_copyUrlsItem);

        menu.Items.Add(new ToolStripSeparator());

   _screenMenu = new ToolStripMenuItem("Bildschirm / Bereich");
   menu.Items.Add(_screenMenu);
   _selectionMenu = new CaptureSelectionMenu(_settings, _capture, _screenMenu, () => _pipeline.RefreshRoi());
   _selectionMenu.Apply();     // gespeicherte Auswahl (Bildschirm oder Bereich) anwenden
   _selectionMenu.Rebuild();

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Einstellungen öffnen (settings.json)", null, (_, _) => OpenSettingsFile());
        menu.Items.Add("Logordner öffnen", null, (_, _) => OpenFolder(Path.Combine(_settings.ConfigDirectory, "Logs")));

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Einstellungen neu laden", null, async (_, _) => await ReloadSettingsAsync());
        menu.Items.Add("App neu starten", null, (_, _) => RestartApplication());

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Beenden", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "VM Screen Streamer",
            ContextMenuStrip = menu,
            Visible = true
        };

        UpdateStreamingState();
        Log.Info($"VM Screen Streamer {typeof(TrayApplicationContext).Assembly.GetName().Version} gestartet. Display: {_capture.GetSelectedScreen().DeviceName}");
        Log.Info($"Gestartet. Display: {_capture.GetSelectedScreen().DeviceName}");

   var resume = Environment.GetCommandLineArgs().Contains("--resume-streaming");

   if (_settings.AutoStartStreaming || resume)
       ScheduleAutoStart();
    }

    // ------------------------------------------------------------------
    // Streaming
    // ------------------------------------------------------------------

    /// <summary>Startet das Streaming nach kurzer Verzögerung; der Timer läuft auf dem UI-Thread.</summary>
    private void ScheduleAutoStart()
    {
        var delay = Math.Max(1, _settings.AutoStartDelaySeconds);
        Log.Info($"Autostart: Streaming startet in {delay} s.");
        _status.Text = $"Autostart in {delay} s …";

        var timer = new System.Windows.Forms.Timer { Interval = delay * 1000 };

        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            await StartStreamingAsync(interactive: false);
        };

        timer.Start();
    }

    private async Task StartStreamingAsync(bool interactive)
    {
        if (_busy || _pipeline.IsRunning)
            return;

        _busy = true;
        UpdateStreamingState();
        SetStatus("Streaming wird gestartet …");

        try
        {
            await _pipeline.StartAsync(_settings.WriteDebugFiles, serveRtsp: true);

            Log.Info("RTSP-URLs: " + string.Join(", ", _pipeline.RtspUrls));
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());

            if (interactive)
            {
                MessageBox.Show(ex.Message, "Streaming konnte nicht gestartet werden");
            }
            else
            {
                // Autostart läuft unbeaufsichtigt: kein modaler Dialog, sondern eine Benachrichtigung.
                _tray.ShowBalloonTip(
                    10000,
                    "VM Screen Streamer",
                    "Autostart fehlgeschlagen: " + ex.Message,
                    ToolTipIcon.Error);
            }
        }
        finally
        {
            _busy = false;
            UpdateStreamingState();
        }
    }

    private async Task StopStreamingAsync()
    {
        if (_busy || !_pipeline.IsRunning)
            return;

        _busy = true;
        UpdateStreamingState();
        SetStatus("Streaming wird gestoppt …");

        try
        {
            await _pipeline.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());
        }
        finally
        {
            _busy = false;
            UpdateStreamingState();
        }
    }

    /// <summary>Setzt Statuszeile, Tooltip und die Verfügbarkeit der Menüpunkte passend zum Zustand.</summary>
    private void UpdateStreamingState()
    {
        var running = _pipeline.IsRunning;

        _startItem.Enabled = !running && !_busy;
        _stopItem.Enabled = running && !_busy;
        _copyUrlsItem.Enabled = running;

        if (_busy)
            return; // Statuszeile zeigt dann den Zwischenzustand

        if (running)
        {
            SetStatus($"Streaming läuft – {_pipeline.Encoders.Count} Profile, RTSP-Port {_settings.RtspPort}");
            _tray.Text = "VM Screen Streamer – läuft";
        }
        else
        {
            SetStatus("Bereit – Streaming gestoppt");
            _tray.Text = "VM Screen Streamer";
        }
    }

    private void SetStatus(string text) => _status.Text = text;

    private static Icon LoadTrayIcon()
    {
        var assembly = typeof(TrayApplicationContext).Assembly;

        using var stream = assembly.GetManifestResourceStream(
            "VmScreenStreamer.Resources.app.ico")
            ?? throw new InvalidOperationException(
                "Tray-Icon konnte nicht geladen werden.");

        using var temporaryIcon = new Icon(stream);

        return (Icon)temporaryIcon.Clone();
    }
    
    // ------------------------------------------------------------------
    // Bildschirmauswahl
    // ------------------------------------------------------------------

    private void RefreshScreenMenu()
    {
        _screenMenu.DropDownItems.Clear();

        var screens = Screen.AllScreens;

        if (screens.Length == 0)
        {
            _screenMenu.DropDownItems.Add("Keine Bildschirme gefunden").Enabled = false;
            return;
        }

        var selectedScreen = _capture.GetSelectedScreen();

        foreach (var screen in screens)
        {
            var bounds = screen.Bounds;

            var label =
                $"{screen.DeviceName} – {bounds.Width}x{bounds.Height}" +
                (screen.Primary ? " (Hauptbildschirm)" : "");

            var item = new ToolStripMenuItem(label)
            {
                Checked = screen.DeviceName == selectedScreen.DeviceName,
                CheckOnClick = false,
                Tag = screen.DeviceName
            };

            item.Click += (_, _) => SelectScreen(screen.DeviceName);

            _screenMenu.DropDownItems.Add(item);
        }
    }

    private void SelectScreen(string deviceName)
    {
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == deviceName);

        if (screen == null)
        {
            MessageBox.Show("Der ausgewählte Bildschirm ist nicht mehr verfügbar.", "Bildschirmauswahl");
            RefreshScreenMenu();
            return;
        }

        _capture.SelectDisplay(deviceName);

        _settings.SelectedDisplayDeviceName = deviceName;
        _settings.Save();

        Log.Info($"Display gewählt: {deviceName}, {screen.Bounds.Width}x{screen.Bounds.Height}");

        RefreshScreenMenu();
        UpdateStreamingState();
    }

    // ------------------------------------------------------------------
    // Hilfsfunktionen
    // ------------------------------------------------------------------

 private async Task ReloadSettingsAsync()
   {
       if (_busy)
           return;

       if (!StreamerSettings.TryLoad(out var fresh, out var error))
       {
           MessageBox.Show(
               $"{error}\n\nDie bisherigen Einstellungen bleiben aktiv.",
               "Einstellungen neu laden");
           return;
       }

       var wasRunning = _pipeline.IsRunning;

       if (wasRunning)
           await StopStreamingAsync();

       _settings.CopyFrom(fresh!);
       Log.Level = _settings.LogLevel;

       _selectionMenu.Apply();
       _selectionMenu.Rebuild();

       Log.Info("Einstellungen neu geladen.");

       if (wasRunning)
           await StartStreamingAsync(interactive: true);
       else
           UpdateStreamingState();
   }

   private void RestartApplication()
   {
       var running = _pipeline.IsRunning;

       if (running &&
           MessageBox.Show(
               "Der Stream wird kurz unterbrochen. Jetzt neu starten?",
               "VM Screen Streamer neu starten",
               MessageBoxButtons.YesNo,
               MessageBoxIcon.Question) != DialogResult.Yes)
       {
           return;
       }

       try
       {
           var exe = Environment.ProcessPath;

           if (string.IsNullOrEmpty(exe))
               throw new InvalidOperationException("Der Pfad der Anwendung ist unbekannt.");

           var arguments = "--restart" + (running ? " --resume-streaming" : "");

           // Beim Start über "dotnet X.dll" (Entwicklung) muss die dll mitgegeben werden.
           if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments = $"\"{Environment.GetCommandLineArgs()[0]}\" " + arguments;
           Process.Start(new ProcessStartInfo(exe, arguments)
           {
               UseShellExecute = false,
               WorkingDirectory = AppContext.BaseDirectory
           });

           Log.Info("Neustart: Die neue Instanz wartet, bis diese beendet ist.");
       }
       catch (Exception ex)
       {
           Log.Error($"Neustart fehlgeschlagen: {ex}");
           MessageBox.Show(ex.Message, "Neustart fehlgeschlagen");
           return;
       }

       ExitThread();
   }
    private void OpenSettingsFile()
    {
        var path = Path.Combine(_settings.ConfigDirectory, "settings.json");

        try
        {
            if (!File.Exists(path))
                _settings.Save();

            // Notepad statt Dateizuordnung: .json hat nicht auf jedem Rechner ein Standardprogramm.
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());
            MessageBox.Show(ex.Message, "settings.json konnte nicht geöffnet werden");
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    protected override void ExitThreadCore()
    {
        _tray.Visible = false;
        _tray.Dispose();

        Task.Run(() => _pipeline.StopAsync()).GetAwaiter().GetResult();
        _capture.Dispose();

        Log.Info("Beendet.");

        base.ExitThreadCore();
    }
}