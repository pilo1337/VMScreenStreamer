using System.Drawing;
using VmScreenStreamer.Capture;
using VmScreenStreamer.Infrastructure;
using VmScreenStreamer.Models;

namespace VmScreenStreamer;

/// <summary>
/// Das Tray-Untermenü "Bildschirm / Bereich": Bildschirme zur Auswahl, ein gespeicherter Bildausschnitt (Region)
/// und das Festlegen eines neuen Ausschnitts im Snipping-Tool-Stil. Kümmert sich auch darum, die gespeicherte Auswahl
/// auf die Aufnahme anzuwenden – beim Start und nach jeder Änderung (live, auch während des Streamings).
/// </summary>
internal sealed class CaptureSelectionMenu
{
    private readonly StreamerSettings _settings;
    private readonly GdiDesktopCapture _capture;
    private readonly ToolStripMenuItem _menu;
    private readonly Action? _onChanged;

    private bool _selecting;

    /// <param name="onChanged">Wird nach jeder Änderung der Auswahl aufgerufen (die Pipeline liest dann den ROI neu ein).</param>
    public CaptureSelectionMenu(StreamerSettings settings, GdiDesktopCapture capture, ToolStripMenuItem menu, Action? onChanged = null)
    {
        _settings = settings;
        _capture = capture;
        _menu = menu;
        _onChanged = onChanged;
    }

    /// <summary>Wendet die gespeicherte Auswahl (Bildschirm oder Bereich) auf die Aufnahme an.</summary>
    public void Apply()
    {
        // Automatische Streams: Die Pipeline schneidet den ROI selbst aus der Aufnahme des ROI-Bildschirms aus,
        // die Tray-Aufnahme wird nicht benutzt. Nur die Pipeline benachrichtigen.
        if (_settings.AutoStreams)
        {
            _onChanged?.Invoke();
            return;
        }

        ApplyToCapture();
        _onChanged?.Invoke();
    }

    private void ApplyToCapture()
    {
        var region = _settings.Region;

        if (_settings.UseRegion && region != null)
        {
            if (Screen.AllScreens.Any(s => string.Equals(s.DeviceName, region.DisplayDeviceName, StringComparison.OrdinalIgnoreCase)))
            {
                _capture.SetRegion(
                    region.DisplayDeviceName,
                    new Rectangle(region.X, region.Y, region.Width, region.Height));

                return;
            }

            Log.Warning($"Bildausschnitt: Bildschirm '{region.DisplayDeviceName}' ist nicht vorhanden – es wird der ganze Bildschirm gestreamt.");
        }

        _capture.ClearRegion();
        _capture.SelectDisplay(_settings.SelectedDisplayDeviceName);
    }

    public void Rebuild()
    {
        _menu.DropDownItems.Clear();

        if (_settings.AutoStreams)
        {
            RebuildRoiOnly();
            return;
        }

        _menu.Text = "Bildschirm / Bereich";

        var screens = Screen.AllScreens;

        if (screens.Length == 0)
        {
            _menu.DropDownItems.Add("Keine Bildschirme gefunden").Enabled = false;
            return;
        }

        var regionActive = _capture.HasRegion;
        var selectedScreen = _capture.GetSelectedScreen();

        foreach (var screen in screens)
        {
            var bounds = screen.Bounds;

            var label =
                $"{screen.DeviceName} – {bounds.Width}x{bounds.Height}" +
                (screen.Primary ? " (Hauptbildschirm)" : "");

            var item = new ToolStripMenuItem(label)
            {
                Checked = !regionActive && screen.DeviceName == selectedScreen.DeviceName,
                CheckOnClick = false
            };

            var deviceName = screen.DeviceName;
            item.Click += (_, _) => SelectScreen(deviceName);

            _menu.DropDownItems.Add(item);
        }

        _menu.DropDownItems.Add(new ToolStripSeparator());

        var region = _settings.Region;

        if (region != null)
        {
            var regionItem = new ToolStripMenuItem(
                $"Bereich {region.Width}×{region.Height} auf {ShortName(region.DisplayDeviceName)}")
            {
                Checked = regionActive,
                CheckOnClick = false
            };

            regionItem.Click += (_, _) => SelectRegion();
            _menu.DropDownItems.Add(regionItem);
        }

        var defineItem = new ToolStripMenuItem(region == null ? "Bereich festlegen …" : "Neuen Bereich festlegen …");
        defineItem.Click += async (_, _) => await DefineRegionAsync();
        _menu.DropDownItems.Add(defineItem);

        if (region != null)
        {
            var removeItem = new ToolStripMenuItem("Gespeicherten Bereich entfernen");
            removeItem.Click += (_, _) => RemoveRegion();
            _menu.DropDownItems.Add(removeItem);
        }
    }

    /// <summary>Automatische Streams: Jeder Bildschirm hat seinen eigenen Stream, gewählt wird nur noch der ROI.</summary>
    private void RebuildRoiOnly()
    {
        _menu.Text = "ROI-Bereich (/roi)";

        var region = _settings.Region;

        var info = new ToolStripMenuItem(
            region == null
                ? "Kein Bereich gespeichert – /roi zeigt den ersten Bildschirm"
                : $"/roi: {region.Width}×{region.Height} ab ({region.X},{region.Y}) auf {ShortName(region.DisplayDeviceName)}")
        {
            Enabled = false
        };
        _menu.DropDownItems.Add(info);

        _menu.DropDownItems.Add(new ToolStripSeparator());

        var defineItem = new ToolStripMenuItem(region == null ? "Bereich festlegen …" : "Neuen Bereich festlegen …");
        defineItem.Click += async (_, _) => await DefineRegionAsync();
        _menu.DropDownItems.Add(defineItem);

        if (region != null)
        {
            var removeItem = new ToolStripMenuItem("Gespeicherten Bereich entfernen");
            removeItem.Click += (_, _) => RemoveRegion();
            _menu.DropDownItems.Add(removeItem);
        }
    }

    private void SelectScreen(string deviceName)
    {
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == deviceName);

        if (screen == null)
        {
            MessageBox.Show("Der ausgewählte Bildschirm ist nicht mehr verfügbar.", "Bildschirmauswahl");
            Rebuild();
            return;
        }

        _settings.SelectedDisplayDeviceName = deviceName;
        _settings.UseRegion = false;
        _settings.Save();

        Apply();
        Rebuild();

        Log.Info($"Display gewählt: {deviceName}, {screen.Bounds.Width}x{screen.Bounds.Height}");
    }

    private void SelectRegion()
    {
        if (_settings.Region == null)
            return;

        _settings.UseRegion = true;
        _settings.SelectedDisplayDeviceName = _settings.Region.DisplayDeviceName;
        _settings.Save();

        Apply();
        Rebuild();

        Log.Info($"Bildausschnitt gewählt: {Describe(_settings.Region)}");
    }

    private void RemoveRegion()
    {
        _settings.Region = null;
        _settings.UseRegion = false;
        _settings.Save();

        Apply();
        Rebuild();

        Log.Info("Gespeicherter Bildausschnitt entfernt, es wird der ganze Bildschirm gestreamt.");
    }

    private async Task DefineRegionAsync()
    {
        if (_selecting)
            return;

        _selecting = true;

        try
        {
            // Kurz warten, bis das Tray-Menü vollständig ausgeblendet ist, sonst landet es im eingefrorenen Bild.
            await Task.Delay(300);

            var selection = await RegionSelector.SelectAsync();

            if (selection == null)
                return; // abgebrochen

            _settings.Region = new CaptureRegion
            {
                DisplayDeviceName = selection.DisplayDeviceName,
                X = selection.Area.X,
                Y = selection.Area.Y,
                Width = selection.Area.Width,
                Height = selection.Area.Height
            };

            _settings.UseRegion = true;
            _settings.SelectedDisplayDeviceName = selection.DisplayDeviceName;
            _settings.Save();

            Apply();
            Rebuild();

            Log.Info($"Bildausschnitt festgelegt: {Describe(_settings.Region)}");
        }
        catch (Exception ex)
        {
            Log.Error($"Bereichsauswahl fehlgeschlagen: {ex}");
            MessageBox.Show(ex.Message, "Bereich festlegen");
        }
        finally
        {
            _selecting = false;
        }
    }

    private static string Describe(CaptureRegion region) =>
        $"{region.Width}x{region.Height} ab ({region.X},{region.Y}) auf {region.DisplayDeviceName}";

    private static string ShortName(string deviceName) => deviceName.TrimStart('\\', '.');
}
