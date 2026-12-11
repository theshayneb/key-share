using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace KeyShare;

/// <summary>
/// Brings back taskbar icons that Windows 11 sometimes loses after monitors
/// come and go (for example when a KVM switch moves the screens to another PC).
///
/// The manual fix is to open Taskbar settings and switch any option off and on
/// again, which makes the taskbar lay itself out afresh. This does the same with
/// "Show badges on taskbar apps": it flips the setting, tells Explorer, and puts
/// it back a moment later. The setting always ends where it started.
/// </summary>
internal static class TaskbarFixer
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string Value = "TaskbarBadges";
    private static int _running;

    public static Task RefreshAsync(string reason) => Task.Run(() =>
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return; // one at a time
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            object? original = key.GetValue(Value);
            int current = original is int v ? v : 1; // badges are on unless set otherwise
            Log.Info($"Refreshing the taskbar ({reason})");
            try
            {
                key.SetValue(Value, current == 0 ? 1 : 0, RegistryValueKind.DWord);
                Announce();
                // Leave it long enough for the taskbar to act on it: flipped straight back,
                // Windows may treat it as no change at all and skip the re-layout.
                Thread.Sleep(2500);
            }
            finally
            {
                if (original is int) key.SetValue(Value, current, RegistryValueKind.DWord);
                else key.DeleteValue(Value, throwOnMissingValue: false);
                Announce();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Refreshing the taskbar", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    });

    // ---- Restarting the taskbar ---------------------------------------------------

    /// <summary>
    /// The stronger fix: restarts Windows Explorer (the taskbar, Start menu and desktop),
    /// which always lays the taskbar out afresh. It uses Windows' Restart Manager, the
    /// same way installers restart Explorer, so Explorer closes cleanly and comes back
    /// with its folder windows. The screen blinks for a moment.
    /// </summary>
    public static Task RestartExplorerAsync(string reason) => Task.Run(() =>
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            Log.Info($"Restarting the taskbar ({reason})");
            int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            var explorers = System.Diagnostics.Process.GetProcessesByName("explorer").Where(p => p.SessionId == session).ToList();
            var apps = explorers.Select(p =>
            {
                long start = p.StartTime.ToFileTime();
                return new RM_UNIQUE_PROCESS { dwProcessId = p.Id, startLow = (uint)start, startHigh = (uint)(start >> 32) };
            }).ToArray();
            foreach (var p in explorers) p.Dispose();

            bool restarted = false;
            if (apps.Length > 0 && RmStartSession(out uint rm, 0, new System.Text.StringBuilder(64)) == 0)
            {
                try
                {
                    if (RmRegisterResources(rm, 0, null, (uint)apps.Length, apps, 0, null) == 0 &&
                        RmShutdown(rm, 1 /* RmForceShutdown */, IntPtr.Zero) == 0)
                        restarted = RmRestart(rm, 0, IntPtr.Zero) == 0;
                }
                finally
                {
                    RmEndSession(rm);
                }
            }

            // Make sure the taskbar comes back whatever happened above.
            for (int i = 0; i < 20 && !ExplorerRunning(session); i++) Thread.Sleep(250);
            if (!ExplorerRunning(session))
            {
                Log.Info("Explorer didn't come back by itself; starting it");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
            Log.Info(restarted ? "Taskbar restarted" : "Taskbar restart finished (Restart Manager didn't handle it)");
        }
        catch (Exception ex)
        {
            Log.Error("Restarting the taskbar", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    });

    private static bool ExplorerRunning(int session)
    {
        var all = System.Diagnostics.Process.GetProcessesByName("explorer");
        bool any = all.Any(p => p.SessionId == session);
        foreach (var p in all) p.Dispose();
        return any;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS { public int dwProcessId; public uint startLow, startHigh; }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[]? fileNames, uint apps,
        RM_UNIQUE_PROCESS[] applications, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint session, int flags, IntPtr callback);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmRestart(uint session, int reserved, IntPtr callback);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    /// <summary>Tells Explorer the taskbar settings changed, as the Settings app does.</summary>
    private static void Announce() =>
        SendMessageTimeout(new IntPtr(0xFFFF) /* HWND_BROADCAST */, 0x001A /* WM_SETTINGCHANGE */, IntPtr.Zero,
            "TraySettings", 0x0002 /* SMTO_ABORTIFHUNG */, 2000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeoutMs, out IntPtr result);
}
