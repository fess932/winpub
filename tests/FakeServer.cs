using System.Net;
using System.Text;
using WinPub;

/// <summary>Answers like kino.pub, including its habit of mixing strings and numbers.</summary>
class FakeServer : IDisposable
{
    readonly HttpListener listener = new();
    readonly List<string> calls = [];
    readonly string url;
    readonly byte[] zip = Zip();
    int polls;
    bool settings;

    public string Url => url;
    public int Refreshes;
    public int RefreshStatus = 200;
    public int Time = 100, Watched;
    public bool NewEpisode, NoLinks, Folder, Later;
    public bool Broken;
    public int Forbidden;
    public List<string> Log => calls;

    public FakeServer()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        listener.Prefixes.Add(url + "/");
        listener.Start();
        _ = Serve();
    }

    public (Api, State) Client(string dir, string? access = "access1")
    {
        var state = State.Load(Path.Combine(dir, Guid.NewGuid().ToString(), "state.json"));
        (state.Access, state.Refresh) = (access, access == null ? null : "refresh1");
        return (new Api(state, url) { RetryDelay = TimeSpan.FromMilliseconds(5) }, state);
    }

    public int Calls(string start) { lock (calls) return calls.Count(c => c.StartsWith(start)); }

    public void Dispose() => listener.Close();

    async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
            using var reader = new StreamReader(c.Request.InputStream);
            if (c.Request.RawUrl == "/app.zip")
            {
                c.Response.Close(zip, false);
                continue;
            }
            var (status, body) = Answer(c.Request.RawUrl!, await reader.ReadToEndAsync(), c.Request.Headers["Authorization"]);
            c.Response.StatusCode = status;
            c.Response.Close(Encoding.UTF8.GetBytes(body), false);
        }
    }

    static string Set(ref bool field, bool value)
    {
        field = value;
        return "{}";
    }

    (int, string) Answer(string path, string form, string? auth)
    {
        if (path == "/oauth2/device" && form.Contains("device_code"))
            return (200, """{"code":"dev","user_code":"AB123","verification_uri":"https://x/device","interval":"5","expires_in":300}""");
        if (path == "/oauth2/device")
            return polls++ == 0 ? (400, """{"error":"authorization_pending"}""") : (200, Tokens(1));
        if (path == "/oauth2/token")
        {
            Refreshes++;
            return RefreshStatus == 200 ? (200, Tokens(2)) : (RefreshStatus, """{"error":"invalid_refresh_token"}""");
        }
        path = path["/v1/".Length..];
        lock (calls) calls.Add(path);
        if (Forbidden > 0 && Forbidden-- > 0) return (403, "blocked");
        if (Broken) return (500, "oops");
        if (auth == "Bearer old") return (401, """{"status":401}""");
        if (path.StartsWith("device/9/settings")) settings = form.Contains("support4k=1");
        var on = settings ? 1 : 0;
        const string file = """{"w":W,"quality":"x","url":{"http":"h","hls4":"U"}}""";
        var files = file.Replace("W", "1920").Replace("U", "full-hd") + "," + file.Replace("W", "3840").Replace("U", "four-k");
        return path switch
        {
            "device/info" => (200, $$$$"""{"device":{"id":9,"settings":{"supportHevc":{"value":{{{{on}}}}},"supportHdr":{"value":{{{{on}}}}},"support4k":{"value":"{{{{on}}}}"} } } }"""),
            "history?perpage=50" => (200, """{"history":[{"last_seen":200,"item":{"id":2}},{"last_seen":100,"item":{"id":1}},{"last_seen":"50","item":{"id":2}}]}"""),
            "bookmarks" => (200, Folder ? """{"items":[{"id":"3","title":"Другое"},{"id":4,"title":"Буду смотреть"}]}""" : """{"items":[{"id":"3","title":"Другое"}]}"""),
            "bookmarks/create" => (200, Set(ref Folder, true)),
            "bookmarks/get-item-folders?item=5" => (200, Later ? """{"folders":[{"id":4,"title":"Буду смотреть"}]}""" : """{"folders":[]}"""),
            "bookmarks/add" when form == "item=5&folder=4" => (200, Set(ref Later, true)),
            "bookmarks/remove-item" when form == "item=5&folder=4" => (200, Set(ref Later, false)),
            "release" => (200, $$$"""
                {"tag_name":"v1.10.0","body":"notes","assets":[{"name":"WinPub.zip","browser_download_url":"{{{url}}}/app.zip","digest":"sha256:{{{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zip)).ToLower()}}}"}]}
                """),
            "items/5" => (200, $$$"""
                {"item":{"id":5,"title":"Сериал","year":2020,"plot":null,"duration":{"average":1000.5},"kinopoisk_rating":7.25,
                 "seasons":[{"number":1,"episodes":[
                   {"id":77,"number":1,"title":"a","duration":1000,"files":[{{{files}}}],"subtitles":[{"lang":"rus","url":"s.srt"},{"lang":"eng","url":null}]},
                   {"number":3,"title":"c","duration":1000,"files":[]}]},
                  {"number":2,"episodes":[{"number":1,"title":"d","duration":1000}{{{(NewEpisode ? ",{\"number\":2}" : "")}}}]}]}}
                """),
            "items/media-links?mid=77" => NoLinks ? (404, "{}") : (200, """{"files":[{"w":3840,"urls":{"hls4":"linked"}}],"subtitles":[]}"""),
            "watching?id=5" => (200, $$$"""
                {"item":{"seasons":[{"number":1,"episodes":[{"number":1,"time":{{{Time}}}0,"status":1},{"number":3,"time":{{{Time}}},"status":0}]},
                 {"number":2,"episodes":[{"number":1,"time":0,"status":-1}{{{(NewEpisode ? ",{\"number\":2}" : "")}}}]}]}}
                """),
            _ when path.StartsWith("watching/marktime?id=404") => (404, "{}"),
            _ when path.StartsWith("watching/toggle") => (200, $$$"""{"watched":{{{(Watched = path.Contains("status=1") ? 1 : 1 - Watched)}}}}"""),
            "items/404" => (404, "{}"),
            _ when path.StartsWith("items/fresh") => (200, $$$"""
                {"items":[{"id":7,"title":"Кот &amp; пёс","year":"2024","quality":2160,"posters":{"medium":"p.jpg"}}],
                 "pagination":{"total":"2","current":{{{path[^1]}}}}}
                """),
            _ when path.StartsWith("watching/serials") => (200, """{"items":[{"id":1,"title":"s","new":"3","total":"10"}]}"""),
            _ when path.StartsWith("watching/movies") => (200, """{"items":[{"id":2,"title":"m"}]}"""),
            _ => (200, """{"status":200}"""),
        };
    }

    static byte[] Zip()
    {
        var bytes = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(bytes, System.IO.Compression.ZipArchiveMode.Create))
            foreach (var (name, text) in new[] { ("WinPub/WinPub.exe", "new"), ("WinPub/mpv/mpv.exe", "mpv") })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        return bytes.ToArray();
    }

    static string Tokens(int n) => $$$"""{"access_token":"access{{{n}}}","refresh_token":"refresh{{{n}}}","expires_in":3600}""";
}
