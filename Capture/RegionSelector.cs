using System.Drawing;
using System.Drawing.Imaging;

namespace VmScreenStreamer.Capture;

/// <summary>Ergebnis der Bereichsauswahl: Bildschirm und Rechteck relativ zu dessen linker oberer Ecke (Pixel).</summary>
public sealed record RegionSelection(string DisplayDeviceName, Rectangle Area);

/// <summary>
/// Bereichsauswahl wie beim Snipping-Tool: Der Desktop wird eingefroren und abgedunkelt, der Bereich
/// wird mit der Maus aufgezogen. Esc oder Rechtsklick brechen ab.
/// Pro Bildschirm gibt es ein eigenes Overlay; der Bereich liegt immer auf genau einem Bildschirm.
/// </summary>
public static class RegionSelector
{
    /// <summary>Muss auf dem UI-Thread aufgerufen werden. Liefert null bei Abbruch.</summary>
    public static Task<RegionSelection?> SelectAsync()
    {
        var completion = new TaskCompletionSource<RegionSelection?>();
        var forms = new List<RegionOverlayForm>();
        var finished = false;

        void Finish(RegionSelection? result)
        {
            if (finished)
                return;

            finished = true;

            foreach (var form in forms)
                form.Close();

            completion.TrySetResult(result);
        }

        try
        {
            foreach (var screen in Screen.AllScreens)
            {
                var snapshot = TakeSnapshot(screen.Bounds);
                var form = new RegionOverlayForm(screen.Bounds, snapshot);
                var deviceName = screen.DeviceName;

                form.RegionChosen += area => Finish(new RegionSelection(deviceName, area));
                form.Cancelled += () => Finish(null);

                forms.Add(form);
            }

            if (forms.Count == 0)
            {
                completion.TrySetResult(null);
                return completion.Task;
            }

            foreach (var form in forms)
                form.Show();

            // Das Overlay unter dem Mauszeiger bekommt den Fokus (Esc funktioniert nur mit Fokus).
            var cursor = Cursor.Position;
            var active = forms.FirstOrDefault(f => f.Bounds.Contains(cursor)) ?? forms[0];
            active.Activate();
        }
        catch
        {
            Finish(null);
            throw;
        }

        return completion.Task;
    }

    private static Bitmap TakeSnapshot(Rectangle bounds)
    {
        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);

        using var graphics = Graphics.FromImage(bitmap);

        graphics.CopyFromScreen(
            bounds.Left,
            bounds.Top,
            0,
            0,
            bounds.Size,
            CopyPixelOperation.SourceCopy);

        return bitmap;
    }
}

/// <summary>Vollbild-Overlay für genau einen Bildschirm mit eingefrorenem Desktopbild.</summary>
internal sealed class RegionOverlayForm : Form
{
    private const int MinSize = 32;

    private readonly Bitmap _snapshot;
    private readonly Rectangle _screenBounds;

    private Point _anchor;
    private Rectangle _selection;
    private bool _dragging;

    public event Action<Rectangle>? RegionChosen;
    public event Action? Cancelled;

    public RegionOverlayForm(Rectangle screenBounds, Bitmap snapshot)
    {
        _snapshot = snapshot;
        _screenBounds = screenBounds;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        BackColor = Color.Black;
        DoubleBuffered = true;

        // Vor dem ersten Anzeigen setzen, damit das Fenster direkt auf dem richtigen Bildschirm entsteht.
        Bounds = screenBounds;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // Bei gemischter Skalierung (verschiedene DPI je Bildschirm) die Größe noch einmal exakt setzen.
        Bounds = _screenBounds;
        Activate();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // Das Overlay muss genau den Bildschirm in Pixeln überdecken; keine automatische Skalierung.
        e.Cancel = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;

        // Mit expliziter Größe zeichnen: Die DPI-Angabe des Bitmaps soll nicht skalieren.
        g.DrawImage(_snapshot, 0, 0, _snapshot.Width, _snapshot.Height);

        using var dim = new SolidBrush(Color.FromArgb(130, 0, 0, 0));

        if (_selection.IsEmpty)
        {
            g.FillRectangle(dim, ClientRectangle);

            using var font = new Font("Segoe UI", 14f, FontStyle.Bold);
            const string hint = "Bereich mit der Maus aufziehen  –  Esc oder Rechtsklick bricht ab";
            var size = g.MeasureString(hint, font);
            var box = new RectangleF((Width - size.Width) / 2 - 16, 40, size.Width + 32, size.Height + 16);

            using var hintBack = new SolidBrush(Color.FromArgb(200, 20, 20, 20));
            g.FillRectangle(hintBack, box);
            g.DrawString(hint, font, Brushes.White, box.X + 16, box.Y + 8);
            return;
        }

        var r = _selection;

        // Außerhalb der Auswahl abdunkeln, innerhalb bleibt das Bild hell.
        g.FillRectangle(dim, 0, 0, Width, r.Top);
        g.FillRectangle(dim, 0, r.Bottom, Width, Height - r.Bottom);
        g.FillRectangle(dim, 0, r.Top, r.Left, r.Height);
        g.FillRectangle(dim, r.Right, r.Top, Width - r.Right, r.Height);

        using var pen = new Pen(Color.FromArgb(255, 0, 160, 255), 2);
        g.DrawRectangle(pen, r);

        var label = $"{r.Width} × {r.Height}";
        using var labelFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        var labelSize = g.MeasureString(label, labelFont);
        var labelY = r.Top - labelSize.Height - 6 >= 0 ? r.Top - labelSize.Height - 6 : r.Bottom + 6;

        using var labelBack = new SolidBrush(Color.FromArgb(220, 0, 120, 215));
        g.FillRectangle(labelBack, r.Left, labelY, labelSize.Width + 10, labelSize.Height);
        g.DrawString(label, labelFont, Brushes.White, r.Left + 5, labelY);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button == MouseButtons.Right)
        {
            Cancel();
            return;
        }

        if (e.Button != MouseButtons.Left)
            return;

        _anchor = Clamp(e.Location);
        _selection = Rectangle.Empty;
        _dragging = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_dragging)
            return;

        var point = Clamp(e.Location);

        _selection = Rectangle.FromLTRB(
            Math.Min(_anchor.X, point.X),
            Math.Min(_anchor.Y, point.Y),
            Math.Max(_anchor.X, point.X),
            Math.Max(_anchor.Y, point.Y));

        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (!_dragging || e.Button != MouseButtons.Left)
            return;

        _dragging = false;

        if (_selection.Width < MinSize || _selection.Height < MinSize)
        {
            // Zu klein (versehentlicher Klick): Auswahl verwerfen, der Nutzer kann neu aufziehen.
            _selection = Rectangle.Empty;
            Invalidate();
            return;
        }

        // Gerade Maße (Voraussetzung für YUV420-Video).
        var area = new Rectangle(_selection.X, _selection.Y, _selection.Width & ~1, _selection.Height & ~1);

        BeginInvoke(new Action(() => RegionChosen?.Invoke(area)));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.KeyCode == Keys.Escape)
            Cancel();
    }

    private void Cancel() => BeginInvoke(new Action(() => Cancelled?.Invoke()));

    private Point Clamp(Point point) =>
        new(Math.Clamp(point.X, 0, Width - 1), Math.Clamp(point.Y, 0, Height - 1));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _snapshot.Dispose();

        base.Dispose(disposing);
    }
}
