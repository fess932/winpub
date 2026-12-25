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

public record CardPage(List<Card> Cards, bool More);

public record Video(int Id, int Season, int Number, string Title, int Duration, int Time, int Status, JsonNode Node)
{
    /// <summary>Where to continue from. A finished video starts over.</summary>
    public int Resume => Finished(Time, Duration) ? 0 : Time;

    public static bool Finished(double time, double duration) => duration > 0 && time >= duration * 0.9;
}

public record Item(int Id, string Title, string Info, string Plot, string? Poster, bool IsSerial, List<Video> Videos, DateTime Loaded)
{
    /// <summary>True when both would look the same on the screen.</summary>
    public bool Same(Item other) => this with { Videos = Videos, Loaded = other.Loaded } == other with { Videos = Videos }
        && Videos.Select(v => v with { Node = null! }).SequenceEqual(other.Videos.Select(v => v with { Node = null! }));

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

    readonly State state;
    readonly string host;
    readonly HttpClient http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = TimeSpan.FromSeconds(30) };
    readonly SemaphoreSlim refreshing = new(1), sending = new(1);
    readonly DiskCache cache;

    public Gate Gate { get; }
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    public Api(State state, string host = "https://api.srvkp.com")
    {
        this.state = state;
        this.host = host;
        Gate = new Gate(state.Requests);
        cache = new(Path.Combine(state.Folder, "cache"));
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
        state.DeviceChecked = default;
        state.Save();
        cache.Clear();
    }

    // ---- requests ----

    public Task<JsonNode> Get(string path, CancellationToken ct = default, bool store = false) => Send(HttpMethod.Get, path, null, ct, store);

    /// <summary>The last stored answer, however old.</summary>
    public Task<(JsonNode Data, DateTime Loaded)?> GetStored(string path) => Task.Run<(JsonNode, DateTime)?>(() =>
        cache.Read(path) is { } file && Parse(System.Text.Encoding.UTF8.GetString(file.Data)) is { } data ? (data, file.Written) : null);

    public void CleanCache()
    {
        cache.DeleteOld();
        new DiskCache(Path.Combine(state.Folder, "posters")).Clear(); // where versions up to 1.0.1 kept them
    }

    async Task<JsonNode> Send(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct, bool store = false)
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
            var data = Parse(body) ?? throw new ApiException("kino.pub прислал непонятный ответ");
            if (store) await Task.Run(() => cache.Write(path, System.Text.Encoding.UTF8.GetBytes(body)), default);
            return data;
        }
    }

    /// <summary>A poster, from disk when it was downloaded before.</summary>
    public async Task<byte[]> GetImage(string url, CancellationToken ct)
    {
        var key = new Uri(url).AbsolutePath; // the site moves between domains, the pictures stay the same
        if (cache.Read(key) is { } stored) return stored.Data;
        // A stuck poster would hold up everything else, so it gets little time.
        var bytes = await Gate.Run(false, async () =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            return await http.GetByteArrayAsync(url, limit.Token);
        }, ct);
        cache.Write(key, bytes);
        return bytes;
    }

    // ---- content ----

    public static string Q(string s) => Uri.EscapeDataString(s);

    /// <summary>One page of a list. With stored: only from disk, null if it is not there.</summary>
    public async Task<CardPage?> GetCards(string path, int page, bool stored, CancellationToken ct)
    {
        path = $"{path}{(path.Contains('?') ? '&' : '?')}page={page}";
        var r = stored ? (await GetStored(path))?.Data : await Get(path, ct, store: true);
        if (r == null) return null;
        var paging = r["pagination"];
        return new(Cards(r), Int(paging?["current"]) < Int(paging?["total"]));
    }

    /// <summary>Unfinished films and serials, the last watched first.</summary>
    public async Task<CardPage?> GetWatching(bool stored, CancellationToken ct)
    {
        const string serials = "watching/serials", movies = "watching/movies", history = "history?perpage=50";
        var answers = new List<JsonNode?>();
        foreach (var path in new[] { serials, movies, history })
        {
            try
            {
                answers.Add(stored ? (await GetStored(path))?.Data : await Get(path, ct, store: true));
            }
            catch (ApiException) when (path == history)
            {
                answers.Add(null); // only the order depends on it
            }
        }
        if (answers[0] == null || answers[1] == null) return null;
        // The lists carry no dates. The history does, and what was watched here is known without it.
        var seen = Array(answers[2]?["history"]).Select(h => (Id: Int(At(h["item"], "id")), Time: Num(h["last_seen"])))
            .Concat(state.Positions.Values.Select(p => (p.Id, Time: (p.Saved - DateTime.UnixEpoch).TotalSeconds)))
            .GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.Max(h => h.Time));
        return new([.. Cards(answers[0]!).Concat(Cards(answers[1]!)).OrderByDescending(c => seen.GetValueOrDefault(c.Id))], false);
    }

    public const string WatchLater = "Буду смотреть";

    /// <summary>
    /// Puts a film or a serial into the bookmark folder for later, or takes it out. True when it is in now.
    /// The site's own watchlist takes only serials.
    /// </summary>
    public async Task<bool> ToggleLater(int id)
    {
        var folder = Later((await Get("bookmarks", store: true))["items"]);
        if (folder == 0)
        {
            await Send(HttpMethod.Post, "bookmarks/create", new() { ["title"] = WatchLater }, default);
            folder = Later((await Get("bookmarks", store: true))["items"]);
        }
        var added = Later((await Get($"bookmarks/get-item-folders?item={id}"))["folders"]) == 0;
        await Send(HttpMethod.Post, added ? "bookmarks/add" : "bookmarks/remove-item", new() { ["item"] = $"{id}", ["folder"] = $"{folder}" }, default);
        return added;

        static int Later(JsonNode? folders) => Int(Array(folders).FirstOrDefault(f => Str(f["title"]) == WatchLater)?["id"]);
    }

    static List<Card> Cards(JsonNode r) => [.. Array(r["items"]).Select(i => new Card(
        Int(i["id"]), Title(i),
        Int(i["new"]) is > 0 and var n ? $"Новых серий: {n}" : Join(" · ", Year(i), Quality(i)),
        Str(At(i["posters"], "medium")) ?? Str(At(i["posters"], "small"))))];

    /// <summary>The item as last seen, without asking the site. Null if it was never opened.</summary>
    public async Task<Item?> GetStoredItem(int id)
    {
        if (await GetStored($"items/{id}") is not { } item) return null;
        var watching = await GetStored($"watching?id={id}");
        var progress = watching?.Loaded > item.Loaded ? watching : null;
        // What was watched here since then is newer than the stored answer.
        var asked = progress?.Loaded ?? item.Loaded;
        return Build(id, item.Data, progress?.Data, item.Loaded, Local(p => !p.Sent || p.Saved > asked));
    }

    /// <summary>
    /// The item as it is now. Descriptions and old episodes do not change, so a known item costs one small request
    /// for the progress. That answer lists every episode, so a new one is noticed and only then the item is loaded again.
    /// </summary>
    public async Task<Item> GetItem(int id, CancellationToken ct = default)
    {
        // The site knows best, except for what it has not been told. Taken before the request:
        // a position sent meanwhile would be missing from both places.
        var positions = Local(p => !p.Sent);
        var watching = $"watching?id={id}";
        if (await GetStored($"items/{id}") is { } known)
        {
            var progress = await Get(watching, ct, store: true);
            var item = Build(id, known.Data, progress, known.Loaded, positions);
            var episodes = Progress(progress).Keys;
            if (episodes.Count > 0 && episodes.All(item.Videos.Select(v => (v.Season, v.Number)).ToHashSet().Contains)) return item;
        }
        var data = await Get($"items/{id}", ct, store: true);
        var full = Build(id, data, null, DateTime.UtcNow, positions);
        return full.Videos.All(v => v.Node["watching"] is JsonObject) ? full
            : Build(id, data, await Get(watching, ct, store: true), DateTime.UtcNow, positions);
    }

    Dictionary<string, Position> Local(Func<Position, bool> which) => state.Positions.Where(p => which(p.Value)).ToDictionary();

    static Dictionary<(int, int), JsonNode> Progress(JsonNode? answer)
    {
        var result = new Dictionary<(int, int), JsonNode>();
        var w = answer?["item"];
        foreach (var (s, n) in Array(w?["seasons"]).Select((s, n) => (s, n)))
            foreach (var (e, k) in Array(s["episodes"]).Select((e, k) => (e, k))) result[(Number(s, n), Number(e, k))] = e;
        foreach (var (v, k) in Array(w?["videos"]).Select((v, k) => (v, k))) result[(0, Number(v, k))] = v;
        return result;
    }

    static Item Build(int id, JsonNode data, JsonNode? watching, DateTime loaded, Dictionary<string, Position> positions)
    {
        var i = data["item"] ?? throw new ApiException("Такого видео больше нет");
        var seasons = Array(i["seasons"]).ToList();
        var nodes = seasons.Count > 0
            ? seasons.SelectMany((s, n) => Array(s["episodes"]).Select((e, k) => (Season: Number(s, n), Number: Number(e, k), Node: e))).ToList()
            : [.. Array(i["videos"]).Select((v, k) => (Season: 0, Number: Number(v, k), Node: v))];
        var progress = Progress(watching);
        var videos = nodes.Select(n =>
        {
            var w = progress.GetValueOrDefault((n.Season, n.Number)) ?? (n.Node["watching"] as JsonObject);
            var local = positions.GetValueOrDefault(State.Key(id, n.Season, n.Number));
            return new Video(id, n.Season, n.Number, Title(n.Node), Int(n.Node["duration"]),
                local?.Time ?? Int(w?["time"]), local != null ? (local.Watched ? 1 : 0) : w == null ? -1 : Int(w["status"]), n.Node);
        }).ToList();
        var minutes = Int(At(i["duration"], "average")) / 60;
        var info = Join(" · ", Year(i), Join(", ", [.. Array(i["countries"]).Select(Title)]), Join(", ", [.. Array(i["genres"]).Select(Title)]),
            minutes > 0 ? $"{minutes} мин" : "", Quality(i), Rating("Кинопоиск", i["kinopoisk_rating"]), Rating("IMDb", i["imdb_rating"]));
        return new(id, Title(i), info, WebUtility.HtmlDecode(Str(i["plot"]) ?? ""), Str(At(i["posters"], "big")), seasons.Count > 0, videos, loaded);
    }

    /// <summary>The video with fresh links: stored ones expire.</summary>
    public async Task<Video> Relink(Video video, CancellationToken ct)
    {
        if (Int(video.Node["id"]) is > 0 and var media)
        {
            try
            {
                var links = await Get($"items/media-links?mid={media}", ct);
                if (Array(links["files"]).Any(f => Str(At(f["urls"] ?? f["url"], "hls4")) != null)) return video with { Node = links };
            }
            catch (ApiException e) when (e.Status is >= 400 and < 500)
            {
                // fall back to the whole item
            }
        }
        var item = Build(video.Id, await Get($"items/{video.Id}", ct, store: true), null, DateTime.UtcNow, []);
        return video with { Node = item.Videos.FirstOrDefault(v => (v.Season, v.Number) == (video.Season, video.Number))?.Node ?? throw new ApiException("Этой серии больше нет") };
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
            foreach (var key in Local(p => !p.Sent).Keys)
            {
                if (!state.Positions.TryGetValue(key, out var p)) continue;
                var target = $"id={p.Id}&video={p.Video}" + (p.Season > 0 ? $"&season={p.Season}" : "");
                try
                {
                    await Get($"watching/marktime?{target}&time={p.Time}");
                    if (p.Watched || p.Time == 0) await SetWatched(target, p.Watched);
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
                if (state.Positions.GetValueOrDefault(key) == p) state.Positions[key] = p with { Sent = true };
                state.Save();
            }
        }
        finally
        {
            sending.Release();
        }
    }

    async Task SetWatched(string target, bool watched)
    {
        var answer = await Get($"watching/toggle?{target}&status={(watched ? 1 : 0)}");
        // The API documents only flipping. If it flipped the wrong way, flip it back.
        if (Str(answer["watched"]) is { } now && (now is "1" or "true") != watched) await Get($"watching/toggle?{target}");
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
            if (wanted.All(name => On(device?["settings"]?[name])))
            {
                state.DeviceChecked = DateTime.UtcNow;
                state.Save();
                return true;
            }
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

    public static double Num(JsonNode? n) => double.TryParse(Str(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    public static int Int(JsonNode? n) => (int)Num(n);

    static int Number(JsonNode n, int index) => Int(n["number"]) is > 0 and var x ? x : index + 1;

    static string Title(JsonNode n) => WebUtility.HtmlDecode(Str(n["title"]) ?? "");

    static string Year(JsonNode n) => Int(n["year"]) is > 0 and var y ? $"{y}" : "";

    static string Quality(JsonNode n) => Int(n["quality"]) switch { 0 => "", >= 2160 => "4K", var q => $"{q}p" };

    static string Rating(string name, JsonNode? n) => Num(n) > 0 ? string.Create(CultureInfo.InvariantCulture, $"{name} {Num(n):0.0}") : "";

    static string Join(string separator, params string[] parts) => string.Join(separator, parts.Where(p => p != ""));
}
