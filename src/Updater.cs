using System.Diagnostics;
using System.Text.RegularExpressions;

namespace KeyShare;

/// <summary>
/// Updates from GitHub Releases, in the app: checks for a newer release a little after start (and from the tray
/// menu), and replaces this .exe with the new one. A running .exe can be renamed, so: download "X.exe.new", rename
/// X.exe to "X.exe.old", the new one to X.exe, start it with --updated (it waits for this one to close), exit.
/// The .old file is deleted at the next start.
/// </summary>
internal static class Updater
{
    private const string Repo = "theshayneb/key-share";

    internal sealed record Release(Version Version, string Url);

    private static string ExePath => Environment.ProcessPath!;

    internal static Version Current => Normal(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0));

    /// <summary>The release asset this copy should update from: the small exe or the standalone one.</summary>
    private static string AssetName => new FileInfo(ExePath).Length > 10_000_000 ? "KeyShare-standalone.exe" : "KeyShare.exe";

    /// <summary>The newest release if it's newer than this copy, else null. Throws when GitHub can't be reached.</summary>
    internal static async Task<Release?> CheckAsync()
    {
        using var http = Client();
        string json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        return Parse(json, AssetName, Current);
    }

    internal static Release? Parse(string json, string assetName, Version current)
    {
        var tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9]+(?:\\.[0-9]+){1,3})\"");
        var url = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]*/" + Regex.Escape(assetName) + ")\"");
        if (!tag.Success || !url.Success || !Version.TryParse(tag.Groups[1].Value, out var version)) return null;
        return Normal(version) > Normal(current) ? new Release(Normal(version), url.Groups[1].Value) : null;
    }

    private static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>
    /// Downloads the release and puts it in this .exe's place, then starts it. The caller exits next.
    /// The download goes to the temp folder first. If this .exe lives somewhere only administrators
    /// can change (such as Program Files), the swap runs as administrator, which shows one UAC prompt.
    /// </summary>
    internal static async Task InstallAsync(Release release)
    {
        string exe = ExePath;
        string download = Path.Combine(Path.GetTempPath(), $"KeyShare-{release.Version.ToString(3)}-{Guid.NewGuid():N}.exe");
        using (var http = Client())
        {
            byte[] bytes = await http.GetByteArrayAsync(release.Url);
            if (bytes.Length < 10_000 || bytes[0] != 'M' || bytes[1] != 'Z') throw new IOException("The download isn't a program.");
            await File.WriteAllBytesAsync(download, bytes);
        }
        try
        {
            if (CanWriteIn(Path.GetDirectoryName(exe)!))
            {
                Swap(download, exe);
            }
            else
            {
                Log.Info($"{Path.GetDirectoryName(exe)} needs administrator permission; asking for it to update");
                if (!await UnlockService.RunElevatedAsync($"--swap-update \"{download}\""))
                    throw new IOException($"KeyShare is in {Path.GetDirectoryName(exe)}, which needs administrator permission to update, and the update didn't get it.");
            }
        }
        finally
        {
            try { File.Delete(download); } catch { }
        }
        Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false });
    }

    /// <summary>Run as administrator by <see cref="InstallAsync"/>: puts the downloaded copy in place of this .exe.</summary>
    internal static int SwapFromCommandLine(string download)
    {
        try
        {
            Swap(download, ExePath);
            UnlockService.ForgetPendingDelete(Path.GetFullPath(ExePath)); // in case an old version scheduled one
            Log.Info($"Updated {ExePath} as administrator");
            Log.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("Updating as administrator", ex);
            Log.Flush();
            MessageBox.Show("Couldn't update KeyShare:\n\n" + ex.Message, "KeyShare", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>A running .exe can be renamed but not overwritten: move it aside, then copy the new one in.</summary>
    private static void Swap(string download, string exe)
    {
        string old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Copy(download, exe); }
        catch { File.Move(old, exe); throw; } // put this one back
    }

    private static bool CanWriteIn(string folder)
    {
        string probe = Path.Combine(folder, $".keyshare-write-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>At start: the copy an update replaced is no longer running, so it can go.</summary>
    internal static void CleanUp()
    {
        try { File.Delete(ExePath + ".old"); } catch { }
        try { File.Delete(ExePath + ".new"); } catch { }
    }

    private static HttpClient Client()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("app-updater/1.0");
        return http;
    }
}
