namespace VmScreenStreamer;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Nach "Neu starten" wartet die neue Instanz, bis die alte beendet ist.
        var restarting = args.Contains("--restart", StringComparer.OrdinalIgnoreCase);

        // Nur eine Instanz: Eine zweite würde sonst am belegten RTSP-Port scheitern
        // (z. B. wenn der Autostart schon läuft und jemand die exe noch einmal startet).
        using var mutex = new Mutex(initiallyOwned: false, @"Local\VM-Screen-Streamer");

        bool acquired;

        try
        {
            acquired = mutex.WaitOne(restarting ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // Die vorherige Instanz wurde hart beendet; der Mutex gehört jetzt uns.
            acquired = true;
        }

        if (!acquired)
        {
            MessageBox.Show(
                "VM Screen Streamer läuft bereits (Symbol im Infobereich der Taskleiste).",
                "VM Screen Streamer");
            return;
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext());
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
