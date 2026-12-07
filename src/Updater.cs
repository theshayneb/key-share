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

    /// <summary>Downloads the release and puts it in this .exe's place, then starts it. The caller exits next.</summary>
    internal static async Task InstallAsync(Release release)
    {
        string exe = ExePath, fresh = exe + ".new", old = exe + ".old";
        using (var http = Client())
        {
            byte[] bytes = await http.GetByteArrayAsync(release.Url);
            if (bytes.Length < 10_000 || bytes[0] != 'M' || bytes[1] != 'Z') throw new IOException("The download isn't a program.");
            await File.WriteAllBytesAsync(fresh, bytes);
        }
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Move(fresh, exe); }
        catch { File.Move(old, exe); throw; } // put this one back
        Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false });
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
