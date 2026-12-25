using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinPub;

/// <summary>The device is not linked to an account any more: show the code again.</summary>
public class AuthRequiredException() : Exception("Нужно заново привязать устройство");

public class ApiException(string message, int status = 0) : Exception(message)
{
    /// <summary>HTTP status, or 0 when there was no answer.</summary>
    public int Status => status;
}

public record DeviceCode(string Code, string UserCode, string Url, int Interval, int ExpiresIn);

public record Card(int Id, string Title, string Subtitle, string? Poster);

public record Video(int Id, int Season, int Number, string Title, int Duration, int Time, int Status, JsonNode Node)
{
    /// <summary>Where to continue from. A finished video starts over.</summary>
    public int Resume => Finished(Time, Duration) ? 0 : Time;

    public static bool Finished(double time, double duration) => duration > 0 && time >= duration * 0.9;
}

public record Item(int Id, string Title, string Info, string Plot, string? Poster, bool IsSerial, List<Video> Videos)
{
    public DateTime Loaded { get; } = DateTime.UtcNow;

    /// <summary>What the main button plays: the started video, else the first one after the last watched.</summary>
    public Video? Next => Videos.LastOrDefault(v => v.Status == 0 && v.Resume > 0)
        ?? Videos.ElementAtOrDefault(Videos.FindLastIndex(v => v.Status == 1) + 1)
        ?? Videos.FirstOrDefault();
}

public class Api
{
    // The public credentials of the open source Kodi add-on (quarckster/kodi.kino.pub).
    const string ClientId = "xbmc", ClientSecret = "cgg3gtifu46urtfp2zp1nqtba0k2ezxh";
    const string NoAnswer = "kino.pub не отвечает. Проверь интернет.";
    static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(5);

    readonly State state;
    readonly string host;
    readonly HttpClient http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = TimeSpan.FromSeconds(30) };
    readonly SemaphoreSlim refreshing = new(1), sending = new(1);
    readonly Dictionary<string, (DateTime Time, JsonNode Data)> cache = [];

    public Gate Gate { get; }
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    public Api(State state, string host = "https://api.srvkp.com")
    {
        this.state = state;
        this.host = host;
        Gate = new Gate(state.Requests);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinPub/1.0");
    }

    // ---- activation ----

    public async Task<DeviceCode> GetDeviceCode(CancellationToken ct = default)
    {
        var (_, r) = await OAuth("device", new() { ["grant_type"] = "device_code" }, ct);
        return new(Str(r?["code"]) ?? throw new ApiException("kino.pub не выдал код"), Str(r?["user_code"]) ?? "",
            Str(r?["verification_uri"]) ?? "https://kino.pub/device", Math.Max(1, Int(r?["interval"])), Int(r?["expires_in"]));
    }

    /// <summary>True once the user has entered the code, false while waiting.</summary>
    public async Task<bool> TryActivate(DeviceCode code, CancellationToken ct = default)
    {
        var (status, r) = await OAuth("device", new() { ["grant_type"] = "device_token", ["code"] = code.Code }, ct);
        if (SaveTokens(r)) return true;
        if (Str(r?["error"]) == "authorization_pending" || status == HttpStatusCode.TooManyRequests) return false;
        throw new AuthRequiredException();
    }

    bool SaveTokens(JsonNode? r)
    {
        if (Str(r?["access_token"]) is not { } access || Str(r?["refresh_token"]) is not { } refresh) return false;
        (state.Access, state.Refresh) = (access, refresh);
        state.Save();
        return true;
    }

    async Task<(HttpStatusCode, JsonNode?)> OAuth(string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = ClientId;
        form["client_secret"] = ClientSecret;
        return await Gate.Run(true, async () =>
        {
            using var r = await http.PostAsync($"{host}/oauth2/{endpoint}", new FormUrlEncodedContent(form), ct);
            return (r.StatusCode, Parse(await r.Content.ReadAsStringAsync(ct)));
        }, ct);
    }

    /// <summary>Refreshing voids the old tokens, so only one caller may do it.</summary>
    async Task RefreshToken(string? used)
    {
        await refreshing.WaitAsync();
        try
        {
            if (state.Access != used) return;
            if (state.Refresh == null) throw new AuthRequiredException();
            // No cancellation here: losing the answer would lose the login.
            var (status, r) = await OAuth("token", new() { ["grant_type"] = "refresh_token", ["refresh_token"] = state.Refresh }, default);
            if (SaveTokens(r)) return;
            if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
                throw new ApiException($"kino.pub не обновил вход: {(int)status}");
            Logout();
            throw new AuthRequiredException();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new ApiException(NoAnswer);
        }
        finally
        {
            refreshing.Release();
        }
    }

    public void Logout()
    {
        state.Access = state.Refresh = null;
        state.Save();
        lock (cache) cache.Clear();
    }

    // ---- requests ----

    public async Task<JsonNode> Get(string path, CancellationToken ct = default, bool cached = false)
    {
        lock (cache)
            if (cached && cache.TryGetValue(path, out var hit) && DateTime.UtcNow - hit.Time < CacheTime) return hit.Data;
        var data = await Send(HttpMethod.Get, path, null, ct);
        if (cached) lock (cache) cache[path] = (DateTime.UtcNow, data);
        return data;
    }

    async Task<JsonNode> Send(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct)
    {
        var refreshed = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = state.Access;
            HttpStatusCode status;
            string body;
            try
            {
                (status, body) = await Gate.Run(true, async () =>
                {
                    using var request = new HttpRequestMessage(method, $"{host}/v1/{path}");
                    request.Headers.Authorization = new("Bearer", token);
                    if (form != null) request.Content = new FormUrlEncodedContent(form);
                    using var r = await http.SendAsync(request, ct);
                    return (r.StatusCode, await r.Content.ReadAsStringAsync(ct));
                }, ct);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (attempt >= 3) throw new ApiException(NoAnswer);
                await Task.Delay(RetryDelay, ct);
                continue;
            }
            if (status == HttpStatusCode.Unauthorized && !refreshed)
            {
                refreshed = true;
                await RefreshToken(token);
                continue;
            }
            if (status == HttpStatusCode.Unauthorized) throw new AuthRequiredException();
            if ((status == HttpStatusCode.TooManyRequests || (int)status >= 500) && attempt < 3)
            {
                await Task.Delay(RetryDelay, ct);
                continue;
            }
            if ((int)status >= 400) throw new ApiException($"kino.pub ответил ошибкой {(int)status}", (int)status);
            return Parse(body) ?? throw new ApiException("kino.pub прислал непонятный ответ");
        }
    }

    /// <summary>A poster, from disk when it was downloaded before.</summary>
    public async Task<byte[]> GetImage(string url, string cacheDir, CancellationToken ct)
    {
        var file = Path.Combine(cacheDir, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))));
        if (File.Exists(file)) return await File.ReadAllBytesAsync(file, ct);
        // A stuck poster would hold up everything else, so it gets little time.
        var bytes = await Gate.Run(false, async () =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            return await http.GetByteArrayAsync(url, limit.Token);
        }, ct);
        Directory.CreateDirectory(cacheDir);
        var temp = $"{file}.{Guid.NewGuid():N}";
        await File.WriteAllBytesAsync(temp, bytes, default);
        File.Move(temp, file, true);
        return bytes;
    }

    // ---- content ----

    public static string Q(string s) => Uri.EscapeDataString(s);

    public async Task<(List<Card> Cards, bool More)> GetCards(string path, int page, CancellationToken ct)
    {
        var r = await Get($"{path}{(path.Contains('?') ? '&' : '?')}page={page}", ct, cached: true);
        var paging = r["pagination"];
        return (Cards(r), Int(paging?["current"]) < Int(paging?["total"]));
    }

    /// <summary>Unfinished films and serials.</summary>
    public async Task<List<Card>> GetWatching(CancellationToken ct)
    {
        var serials = Get("watching/serials", ct);
        var movies = Get("watching/movies", ct);
        return [.. Cards(await serials), .. Cards(await movies)];
    }

    static List<Card> Cards(JsonNode r) => [.. Array(r["items"]).Select(i => new Card(
        Int(i["id"]), Title(i),
        Int(i["new"]) is > 0 and var n ? $"Новых серий: {n}" : Join(" · ", Year(i), Quality(i)),
        Str(At(i["posters"], "medium")) ?? Str(At(i["posters"], "small"))))];

    public async Task<Item> GetItem(int id, CancellationToken ct = default)
    {
        // Taken before the request: a position sent meanwhile would be missing from both places.
        var positions = new Dictionary<string, Pending>(state.Positions);
        var i = (await Get($"items/{id}", ct))["item"] ?? throw new ApiException("Такого видео больше нет");
        var seasons = Array(i["seasons"]).ToList();
        var nodes = seasons.Count > 0
            ? seasons.SelectMany((s, n) => Array(s["episodes"]).Select((e, k) => (Season: Number(s, n), Number: Number(e, k), Node: e))).ToList()
            : [.. Array(i["videos"]).Select((v, k) => (Season: 0, Number: Number(v, k), Node: v))];
        var watching = new Dictionary<(int, int), JsonNode>();
        if (nodes.Any(n => n.Node["watching"] is not JsonObject))
        {
            var w = (await Get($"watching?id={id}", ct))["item"];
            foreach (var (s, n) in Array(w?["seasons"]).Select((s, n) => (s, n)))
                foreach (var (e, k) in Array(s["episodes"]).Select((e, k) => (e, k))) watching[(Number(s, n), Number(e, k))] = e;
            foreach (var (v, k) in Array(w?["videos"]).Select((v, k) => (v, k))) watching[(0, Number(v, k))] = v;
        }
        var videos = nodes.Select(n =>
        {
            var w = (n.Node["watching"] as JsonObject) ?? watching.GetValueOrDefault((n.Season, n.Number));
            var local = positions.GetValueOrDefault(State.Key(id, n.Season, n.Number));
            return new Video(id, n.Season, n.Number, Title(n.Node), Int(n.Node["duration"]),
                local?.Time ?? Int(w?["time"]), local != null ? (local.Watched ? 1 : 0) : w == null ? -1 : Int(w["status"]), n.Node);
        }).ToList();
        var minutes = Int(At(i["duration"], "average")) / 60;
        var info = Join(" · ", Year(i), Join(", ", [.. Array(i["countries"]).Select(Title)]), Join(", ", [.. Array(i["genres"]).Select(Title)]),
            minutes > 0 ? $"{minutes} мин" : "", Quality(i), Rating("Кинопоиск", i["kinopoisk_rating"]), Rating("IMDb", i["imdb_rating"]));
        return new(id, Title(i), info, WebUtility.HtmlDecode(Str(i["plot"]) ?? ""), Str(At(i["posters"], "big")), seasons.Count > 0, videos);
    }

    /// <summary>The stream to play: HLS4 of the widest file within the limit.</summary>
    public static (string Url, List<(string Url, string Lang)> Subs) PickStream(Video video, int maxWidth)
    {
        var files = Array(video.Node["files"]).OrderByDescending(f => Int(f["w"])).ToList();
        var file = files.FirstOrDefault(f => maxWidth == 0 || Int(f["w"]) <= maxWidth) ?? files.LastOrDefault();
        var urls = file?["url"] ?? file?["urls"];
        var url = Str(urls?["hls4"]) ?? Str(urls?["hls2"]) ?? Str(urls?["hls"]) ?? Str(urls?["http"])
            ?? throw new ApiException("Для этого видео нет ссылки. Проверь подписку.");
        return (url, [.. Array(video.Node["subtitles"]).Where(s => Str(s["url"]) is { Length: > 0 }).Select(s => (Str(s["url"])!, Str(s["lang"]) ?? ""))]);
    }

    /// <summary>Bandwidth of the best variant, for mpv's --hls-bitrate. Null: let mpv pick the highest.</summary>
    public async Task<long?> GetBandwidth(string url, int maxWidth, CancellationToken ct = default)
    {
        if (!url.Contains(".m3u8")) return null;
        try
        {
            return Hls.PickBandwidth(await Gate.Run(true, () => http.GetStringAsync(url, ct), ct), maxWidth);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // ---- positions ----

    /// <summary>Sends saved positions; the ones that fail stay saved for the next try.</summary>
    public async Task SendPositions()
    {
        // One sender at a time: a slow retry must not put an old position over a newer one.
        await sending.WaitAsync();
        try
        {
            foreach (var key in state.Positions.Keys.ToList())
            {
                if (!state.Positions.TryGetValue(key, out var p)) continue;
                var target = $"id={p.Id}&video={p.Video}" + (p.Season > 0 ? $"&season={p.Season}" : "");
                try
                {
                    await Get($"watching/marktime?{target}&time={p.Time}");
                    if (p.Watched) await Get($"watching/toggle?{target}&status=1");
                }
                catch (ApiException e) when (e.Status == 404)
                {
                    // the title is gone from the site: this position will never be accepted
                }
                catch (ApiException e) when (e.Status != 0)
                {
                    continue;
                }
                // The film may have moved on while the request was in flight.
                if (state.Positions.GetValueOrDefault(key) == p) state.Positions.Remove(key);
                state.Save();
            }
        }
        finally
        {
            sending.Release();
        }
    }

    // ---- device ----

    /// <summary>Names the device and turns on 4K, HEVC and HDR for it. False: the account did not accept that.</summary>
    public async Task<bool> SetUpDevice(CancellationToken ct = default)
    {
        await Send(HttpMethod.Post, "device/notify", new() { ["title"] = "WinPub", ["hardware"] = "PC", ["software"] = "Windows" }, ct);
        string[] wanted = ["supportHevc", "supportHdr", "support4k"];
        for (var attempt = 0; ; attempt++)
        {
            var device = (await Get("device/info", ct))["device"];
            if (wanted.All(name => On(device?["settings"]?[name]))) return true;
            if (attempt > 0) return false;
            await Send(HttpMethod.Post, $"device/{Int(device?["id"])}/settings", wanted.ToDictionary(n => n, _ => "1"), ct);
        }
    }

    static bool On(JsonNode? setting) => Str(setting is JsonObject ? setting["value"] : setting) is "1" or "true";

    // ---- the API mixes numbers, strings and nulls for the same fields ----

    static JsonNode? Parse(string body)
    {
        try { return JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static IEnumerable<JsonNode> Array(JsonNode? n) => n is JsonArray a ? a.OfType<JsonNode>() : [];

    static JsonNode? At(JsonNode? n, string key) => n is JsonObject o ? o[key] : null;

    public static string? Str(JsonNode? n) => n is JsonValue ? n.ToString() : null;

    static double Num(JsonNode? n) => double.TryParse(Str(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    public static int Int(JsonNode? n) => (int)Num(n);

    static int Number(JsonNode n, int index) => Int(n["number"]) is > 0 and var x ? x : index + 1;

    static string Title(JsonNode n) => WebUtility.HtmlDecode(Str(n["title"]) ?? "");

    static string Year(JsonNode n) => Int(n["year"]) is > 0 and var y ? $"{y}" : "";

    static string Quality(JsonNode n) => Int(n["quality"]) switch { 0 => "", >= 2160 => "4K", var q => $"{q}p" };

    static string Rating(string name, JsonNode? n) => Num(n) > 0 ? string.Create(CultureInfo.InvariantCulture, $"{name} {Num(n):0.0}") : "";

    static string Join(string separator, params string[] parts) => string.Join(separator, parts.Where(p => p != ""));
}
