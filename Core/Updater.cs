using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WinPub;

public record Release(Version Version, string Notes, string Url, string Sha256);

/// <summary>Replaces the app's own files with the latest GitHub release.</summary>
public class Updater(string latest = "https://api.github.com/repos/fess932/winpub/releases/latest")
{
    const string Old = ".winpub-old";

    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30), DefaultRequestHeaders = { { "User-Agent", "WinPub" } } };

    /// <summary>The latest release if it is newer than the running version, else null.</summary>
    public async Task<Release?> Check(Version current)
    {
        using var response = await http.GetAsync(latest);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // nothing released yet
        response.EnsureSuccessStatusCode();
        var r = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        if (!Version.TryParse((Api.Str(r?["tag_name"]) ?? "").TrimStart('v') + ".0", out var version) || version <= current) return null;
        var asset = Api.Array(r?["assets"]).FirstOrDefault(a => Api.Str(a["name"]) == "WinPub.zip");
        if (Api.Str(asset?["browser_download_url"]) is not { } url || Api.Str(asset?["digest"]) is not { } digest || !digest.StartsWith("sha256:")) return null;
        return new(version, Api.Str(r?["body"]) ?? "", url, digest["sha256:".Length..]);
    }

    /// <summary>Downloads and unpacks the release next to the app. Nothing of the running app changes yet.</summary>
    public async Task Download(Release release, string app, Action<int> percent, CancellationToken ct)
    {
        var folder = Path.Combine(app, ".update");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        var zip = Path.Combine(folder, "WinPub.zip");
        using (var response = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var from = await response.Content.ReadAsStreamAsync(ct);
            await using var to = File.Create(zip);
            var buffer = new byte[1 << 17];
            var (done, shown) = (0L, -1);
            for (int count; (count = await from.ReadAsync(buffer, ct)) > 0;)
            {
                await to.WriteAsync(buffer.AsMemory(0, count), ct);
                done += count;
                var now = (int)(100 * done / (response.Content.Headers.ContentLength ?? long.MaxValue));
                if (now != shown) percent(shown = now);
            }
        }
        await Task.Run(() =>
        {
            using (var file = File.OpenRead(zip))
                if (!Convert.ToHexString(SHA256.HashData(file)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException("Обновление скачалось с ошибкой. Попробуй ещё раз.");
            ZipFile.ExtractToDirectory(zip, folder);
        }, ct);
        if (!File.Exists(Path.Combine(folder, "WinPub", "WinPub.exe"))) throw new ApiException("В обновлении нет WinPub.exe.");
    }

    /// <summary>Puts the downloaded files in place. Windows lets a running program's files be renamed, not overwritten.</summary>
    public static void Install(string app)
    {
        var from = Path.Combine(app, ".update", "WinPub");
        var undo = new Stack<Action>();
        try
        {
            foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(app, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    File.Move(target, target + Old, true);
                    undo.Push(() => File.Move(target + Old, target, true));
                }
                File.Move(file, target);
                undo.Push(() => File.Delete(target));
            }
        }
        catch
        {
            while (undo.TryPop(out var step)) step();
            throw;
        }
    }

    /// <summary>Removes what the last update left behind. Files still in use wait for the next start.</summary>
    public static void CleanUp(string app)
    {
        try
        {
            if (Directory.Exists(Path.Combine(app, ".update"))) Directory.Delete(Path.Combine(app, ".update"), true);
            foreach (var file in Directory.GetFiles(app, "*" + Old, SearchOption.AllDirectories)) File.Delete(file);
            // Up to 1.0.1 the app was 240 files; now it is one, and this list names the ones to remove.
            var list = Path.Combine(app, "WinPub.deps.json");
            if (!File.Exists(list)) return;
            foreach (Match name in Regex.Matches(File.ReadAllText(list), @"([^""/]+\.(dll|exe))"""))
                if (name.Groups[1].Value != "WinPub.exe") File.Delete(Path.Combine(app, name.Groups[1].Value));
            File.Delete(Path.Combine(app, "WinPub.runtimeconfig.json"));
            File.Delete(list);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
