namespace KeyShare;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Lock-screen typing (see UnlockService). These run without the tray app.
        if (args.Contains("--service")) { System.ServiceProcess.ServiceBase.Run(new UnlockServiceHost()); return; }
        if (args.Contains("--unlock-helper"))
        {
            int at = Array.IndexOf(args, "--unlock-helper");
            UnlockHelper.Run(at + 1 < args.Length && int.TryParse(args[at + 1], out int service) ? service : 0);
            return;
        }
        if (args.Contains("--install-service")) { Environment.ExitCode = UnlockService.InstallFromCommandLine(); return; }
        if (args.Contains("--uninstall-service")) { Environment.ExitCode = UnlockService.UninstallFromCommandLine(); return; }
        if (args.Contains("--swap-update"))
        {
            int at = Array.IndexOf(args, "--swap-update");
            Environment.ExitCode = at + 1 < args.Length ? Updater.SwapFromCommandLine(args[at + 1]) : 1;
            return;
        }

        Updater.CleanUp();
        using var single = new Mutex(true, @"Local\KeyShare-single-instance", out bool first);
        if (!first && args.Contains("--updated"))
        {
            // Started by an update: the old copy is closing; wait for it.
            try { first = single.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            // Already running: show its window instead (its tray icon may be out of sight).
            try { using var show = EventWaitHandle.OpenExisting(@"Local\KeyShare-show"); show.Set(); }
            catch { MessageBox.Show("KeyShare is already running. Look for its icon in the system tray.", "KeyShare"); }
            return;
        }

        // Stay alive no matter what: log the problem and keep running.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("UI thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled", (Exception)e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("Background task", e.Exception); e.SetObserved(); };

        // Per-monitor DPI awareness keeps hook and cursor coordinates in real pixels.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Log.Info("KeyShare started");
        Application.Run(new MainForm(startMinimized: args.Contains("--minimized")));
    }
}
