// Runs on any OS: dotnet run --project tests
// Core only: a fake kino.pub server and, when mpv is installed, the real player.
using System.Diagnostics;
using WinPub;

var dir = Directory.CreateTempSubdirectory("winpub-tests").FullName;
var failed = 0;
var tests = new (string Name, Func<Task> Body)[]
{
    ("hls picks the widest variant, not the fattest", () =>
    {
        const string master = """
            #EXTM3U
            #EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=9000000,AVERAGE-BANDWIDTH=1,RESOLUTION=1920x804
            a.m3u8
            #EXT-X-STREAM-INF:AVERAGE-BANDWIDTH=2,BANDWIDTH=8000000,RESOLUTION=3840x1608
            b.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x536
            c.m3u8
            """;
        Equal(8000000L, Hls.PickBandwidth(master, 0));
        Equal(9000000L, Hls.PickBandwidth(master, 1920));
        Equal(2000000L, Hls.PickBandwidth(master, 100));
        Equal(null, Hls.PickBandwidth("#EXTM3U\n#EXTINF:1,\na.ts", 0));
        return Task.CompletedTask;
    }),
    ("gate runs one at a time and lets api calls pass posters", async () =>
    {
        var gate = new Gate(1);
        var order = new List<string>();
        var release = new TaskCompletionSource<int>();
        var first = gate.Run(false, () => release.Task);
        var poster = gate.Run(false, () => { order.Add("poster"); return Task.FromResult(0); });
        using var cts = new CancellationTokenSource();
        var cancelled = gate.Run(false, () => { order.Add("cancelled"); return Task.FromResult(0); }, cts.Token);
        var api = gate.Run(true, () => { order.Add("api"); return Task.FromResult(0); });
        cts.Cancel();
        release.SetResult(0);
        await Task.WhenAll(first, poster, api);
        await Throws<OperationCanceledException>(() => cancelled);
        Equal("api,poster", string.Join(",", order));
    }),
    ("gamepad: press once, then repeat directions only", () =>
    {
        var r = new PadRepeat();
        Equal(Pad.Down | Pad.A, r.Update(Pad.Down | Pad.A, 0));
        Equal(Pad.None, r.Update(Pad.Down | Pad.A, 300));
        Equal(Pad.Down, r.Update(Pad.Down | Pad.A, 401));
        Equal(Pad.None, r.Update(Pad.Down | Pad.A, 450));
        Equal(Pad.None, r.Update(Pad.None, 460));
        Equal(Pad.Down | Pad.A, r.Released);
        Equal(Pad.A, r.Update(Pad.A, 470));
        Equal(Pad.Left | Pad.LT, PadRepeat.Read(0, 255, 0, short.MinValue, 20000));
        Equal(Pad.None, PadRepeat.Read(0, 10, 10, 5000, -5000));
        return Task.CompletedTask;
    }),
    ("state survives a restart and a broken file", () =>
    {
        var path = Path.Combine(dir, "s", "state.json");
        var s = State.Load(path);
        Equal(1, s.Requests);
        s.Access = "token";
        s.Tracks["1"] = new(2, 3);
        s.Save();
        s = State.Load(path);
        Equal("token", s.Access);
        Equal(new Tracks(2, 3), s.Tracks["1"]);
        File.WriteAllText(path, "{oops");
        Equal(null, State.Load(path).Access);
        return Task.CompletedTask;
    }),
    ("update: newer release only, checked download, files replaced", async () =>
    {
        using var server = new FakeServer();
        var app = Directory.CreateDirectory(Path.Combine(dir, "app")).FullName;
        File.WriteAllText(Path.Combine(app, "WinPub.exe"), "old");
        File.WriteAllText(Path.Combine(app, "mine.txt"), "mine");
        var updater = new Updater(server.Url + "/v1/release");
        Equal(null, await updater.Check(new(1, 10, 0, 0)));
        var release = (await updater.Check(new(1, 9, 0, 0)))!;
        await Throws<ApiException>(() => updater.Download(release with { Sha256 = "00" }, app, _ => { }, default));
        Equal("old", File.ReadAllText(Path.Combine(app, "WinPub.exe")));
        await updater.Download(release, app, _ => { }, default);
        Updater.Install(app);
        Equal("new", File.ReadAllText(Path.Combine(app, "WinPub.exe")));
        Equal("mpv", File.ReadAllText(Path.Combine(app, "mpv", "mpv.exe")));
        Updater.CleanUp(app);
        Equal(3, Directory.GetFiles(app, "*", SearchOption.AllDirectories).Length);
    }),
    ("update: a failed install puts the old files back", () =>
    {
        var app = Path.Combine(dir, "app2");
        var next = Directory.CreateDirectory(Path.Combine(app, ".update", "WinPub")).FullName;
        foreach (var name in new[] { "a", "b", "c" })
        {
            File.WriteAllText(Path.Combine(app, name), "old");
            File.WriteAllText(Path.Combine(next, name), "new");
        }
        File.Delete(Path.Combine(app, "b"));
        Directory.CreateDirectory(Path.Combine(app, "b")); // a file cannot go here
        try { Updater.Install(app); throw new Exception("installed"); } catch (IOException) { }
        Equal("old", File.ReadAllText(Path.Combine(app, "a")));
        Equal("old", File.ReadAllText(Path.Combine(app, "c")));
        return Task.CompletedTask;
    }),
    ("update: files of the old many-file version go away, others stay", () =>
    {
        var app = Directory.CreateDirectory(Path.Combine(dir, "app3")).FullName;
        foreach (var name in new[] { "WinPub.exe", "WinPub.dll", "System.Core.dll", "WinPub.runtimeconfig.json", "mine.dll" }) File.WriteAllText(Path.Combine(app, name), "");
        File.WriteAllText(Path.Combine(app, "WinPub.deps.json"), """{"WinPub.dll":{},"lib/net10.0/System.Core.dll":{}}""");
        Updater.CleanUp(app);
        Equal("WinPub.exe,mine.dll", string.Join(",", Directory.GetFiles(app).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
        return Task.CompletedTask;
    }),
    ("screen: a rate that fits the film", () =>
    {
        int[] tv = [23, 24, 25, 29, 30, 50, 59, 60, 100, 119, 120];
        Equal(119, Display.Choose(23.976, 60, tv));
        Equal(120, Display.Choose(24, 60, tv));
        Equal(100, Display.Choose(25, 60, tv));
        Equal(23, Display.Choose(23.976, 60, [23, 24, 59, 60]));
        Equal(24, Display.Choose(23.976, 60, [24, 60]));
        Equal(null, Display.Choose(23.976, 119, tv));
        Equal(null, Display.Choose(24, 60, [60]));
        Equal(null, Display.Choose(0, 60, tv));
        return Task.CompletedTask;
    }),
    ("picture: only what the video card can do", () =>
    {
        var state = new State { GpuUpscale = true, Motion = Motion.Generated };
        string Scripted(string card) => string.Join(" ", Picture.Options(state, Picture.Parse(card)).Where(o => o.Contains("winpub-")).Select(o => o.Split("winpub-")[1]));
        Equal("upscale=nvidia", Scripted("NVIDIA GeForce RTX 4070"));
        Equal("generate=yes", Scripted("AMD Radeon RX 7800 XT"));
        Equal("upscale=intel", Scripted("Intel(R) Arc(TM) A770"));
        Equal("", Scripted("Parallels Display Adapter (WDDM)"));
        Equal(true, Picture.Options(state, Gpu.Other).Contains("--deband-threshold=100"));
        state.SmoothSquares = false;
        Equal(false, Picture.Options(state, Gpu.Other).Contains("--deband-threshold=100"));
        return Task.CompletedTask;
    }),
    ("activation waits for the code, then saves tokens", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir, access: null);
        var code = await api.GetDeviceCode();
        Equal("AB123", code.UserCode);
        Equal(false, await api.TryActivate(code));
        Equal(true, await api.TryActivate(code));
        Equal("access1", state.Access);
        Equal(true, await api.SetUpDevice());
    }),
    ("many expired calls refresh the token once", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir, access: "old");
        api.Gate.Max = 4;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => api.Get("ok")));
        Equal(1, server.Refreshes);
        Equal("access2", state.Access);
    }),
    ("a server failure during refresh does not log out, a rejected token does", async () =>
    {
        using var server = new FakeServer { RefreshStatus = 503 };
        var (api, state) = server.Client(dir, access: "old");
        await Throws<ApiException>(() => api.Get("ok"));
        Equal("refresh1", state.Refresh);
        server.RefreshStatus = 400;
        await Throws<AuthRequiredException>(() => api.Get("ok"));
        Equal(null, state.Refresh);
    }),
    ("lists: pages, mixed types, stored copy", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir);
        const string path = "items/fresh?type=movie";
        Equal(null, await api.GetCards(path, 1, true, default));
        var page = (await api.GetCards(path, 1, false, default))!;
        Equal(new Card(7, "Кот & пёс", "2024 · 4K", "p.jpg"), page.Cards.Single());
        Equal(true, page.More);
        Equal(false, (await api.GetCards(path, 2, false, default))!.More);
        var stored = (await new Api(state, "http://localhost:1").GetCards(path, 1, true, default))!; // survives a restart
        Equal(page.Cards.Single(), stored.Cards.Single());
        Equal(2, (await api.GetWatching(false, default))!.Cards.Count);
        async Task<string> Order(bool stored) => string.Join(",", (await api.GetWatching(stored, default))!.Cards.Select(c => c.Id));
        Equal("2,1", await Order(false));
        state.Positions["x"] = new(1, 1, 1, 5, 9, false, true, DateTime.UtcNow);
        Equal("1,2", await Order(true));
        api.Logout();
        Equal(null, await api.GetCards(path, 1, true, default));
    }),
    ("posters are downloaded once, whatever the domain", async () =>
    {
        using var server = new FakeServer();
        var (api, _) = server.Client(dir);
        var first = await api.GetImage(server.Url + "/v1/poster.jpg", default);
        var again = await api.GetImage("http://other.localhost:1/v1/poster.jpg?x=1", default);
        Equal(true, first.SequenceEqual(again));
        Equal(1, server.Calls("poster.jpg"));
    }),
    ("the cache keeps everything for 30 days", () =>
    {
        var folder = Path.Combine(dir, "cache");
        var cache = new DiskCache(folder);
        cache.Write("a", [1]);
        var file = new DirectoryInfo(folder).GetFiles().Single();
        file.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-29);
        cache.DeleteOld();
        Equal(1, cache.Read("a")!.Value.Data.Length);
        file.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-31);
        Equal(true, cache.Read("a") == null);
        cache.DeleteOld();
        Equal(false, file.Exists && File.Exists(file.FullName));
        return Task.CompletedTask;
    }),
    ("a known serial is loaded again only when an episode comes out", async () =>
    {
        using var server = new FakeServer();
        var (api, _) = server.Client(dir);
        Equal(null, await api.GetStoredItem(5));
        var item = await api.GetItem(5);
        Equal(true, (await api.GetStoredItem(5))!.Same(item));
        server.Time = 400;
        var later = await api.GetItem(5);
        Equal((400, false), (later.Next!.Resume, later.Same(item)));
        Equal(400, (await api.GetStoredItem(5))!.Next!.Resume);
        Equal(1, server.Calls("items/5"));
        server.NewEpisode = true;
        Equal(4, (await api.GetItem(5)).Videos.Count);
        Equal(2, server.Calls("items/5"));
        await api.GetItem(5);
        Equal(2, server.Calls("items/5"));
    }),
    ("a sent position stays here, but the site's newer one wins", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir);
        await api.GetItem(5);
        state.Positions[State.Key(5, 1, 3)] = new(5, 1, 3, 555, 1000, false, Saved: DateTime.UtcNow.AddSeconds(1));
        await api.SendPositions();
        Equal((1, 0), (state.Positions.Count, Unsent(state)));
        Equal(555, (await api.GetStoredItem(5))!.Next!.Resume);
        server.Time = 700;
        Equal(700, (await api.GetItem(5)).Next!.Resume);
    }),
    ("marking and unmarking reach a site that only knows flipping", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir);
        state.Positions["x"] = new(5, 1, 1, 1000, 1000, true);
        await api.SendPositions();
        Equal(1, server.Watched);
        state.Positions["x"] = new(5, 1, 1, 0, 1000, false);
        await api.SendPositions();
        Equal(0, server.Watched);
        state.Positions["x"] = new(5, 1, 1, 0, 1000, false, Saved: DateTime.UtcNow);
        await api.SendPositions(); // already unmarked: flipped there and back
        Equal(0, server.Watched);
    }),
    ("watch later: makes the folder once, adds, removes", async () =>
    {
        using var server = new FakeServer();
        var (api, _) = server.Client(dir);
        Equal(true, await api.ToggleLater(5));
        Equal(true, server.Later);
        Equal(false, await api.ToggleLater(5));
        Equal(false, server.Later);
        Equal(1, server.Calls("bookmarks/create"));
    }),
    ("fresh links: the small request, else the whole item", async () =>
    {
        using var server = new FakeServer();
        var (api, _) = server.Client(dir);
        var video = (await api.GetItem(5)).Videos[0];
        Equal("linked", Api.PickStream(await api.Relink(video, default), 0).Url);
        server.NoLinks = true;
        Equal("four-k", Api.PickStream(await api.Relink(video, default), 0).Url);
        Equal(2, server.Calls("items/5"));
    }),
    ("serial: progress, next episode, stream", async () =>
    {
        using var server = new FakeServer();
        var (api, state) = server.Client(dir);
        var item = await api.GetItem(5);
        Equal(3, item.Videos.Count);
        Equal((1, 3), (item.Next!.Season, item.Next.Number)); // number 2 does not exist on the server
        Equal(100, item.Next.Resume);
        Equal("four-k", Api.PickStream(item.Videos[0], 0).Url);
        Equal("full-hd", Api.PickStream(item.Videos[0], 1920).Url);
        Equal(1, Api.PickStream(item.Videos[0], 0).Subs.Count);
        // A position that never reached the server wins over the server's one.
        state.Positions[State.Key(5, 1, 3)] = new(5, 1, 3, 555, 1000, false);
        Equal(555, (await api.GetItem(5)).Next!.Resume);
        state.Positions[State.Key(5, 1, 3)] = new(5, 1, 3, 950, 1000, true);
        Equal(2, (await api.GetItem(5)).Next!.Season);
        state.Positions[State.Key(5, 2, 1)] = new(5, 2, 1, 300, 1000, false);
        Equal(300, (await api.GetItem(5)).Next!.Resume);
        await Throws<ApiException>(() => api.GetItem(404));
    }),
    ("positions stay saved until the server takes them", async () =>
    {
        using var server = new FakeServer { Broken = true };
        var (api, state) = server.Client(dir);
        state.Positions["gone"] = new(404, 0, 1, 5, 1000, false);
        state.Positions["x"] = new(5, 1, 3, 950, 1000, true);
        await api.SendPositions();
        Equal(2, Unsent(state));
        server.Broken = false;
        await api.SendPositions();
        Equal(0, Unsent(state));
        Equal(1, server.Calls("watching/toggle?id=5&video=3&season=1&status=1"));
    }),
    ("a block page does not delete positions, and a late retry does not win", async () =>
    {
        using var server = new FakeServer { Forbidden = 1 };
        var (api, state) = server.Client(dir);
        state.Positions["x"] = new(5, 1, 3, 100, 1000, false);
        await api.SendPositions();
        Equal(1, Unsent(state));
        server.Broken = true;
        var old = api.SendPositions();
        state.Positions["x"] = new(5, 1, 3, 950, 1000, false);
        var last = api.SendPositions();
        server.Broken = false;
        await Task.WhenAll(old, last);
        Equal(true, server.Log.Last(c => c.Contains("marktime")).EndsWith("time=950"));
        Equal(0, Unsent(state));
    }),
    ("player: going back to the first audio track is remembered", () => WithMpv(async player =>
    {
        // Separate sources: with several outputs in one, a busy mpv sometimes takes a track change for the end.
        player.ExtraArgs.AddRange(["--audio-file=av://lavfi:sine=duration=60", "--audio-file=av://lavfi:sine=duration=60"]);
        var play = player.Play(Test(60));
        await Until(() => player.Time > 0.1);
        Equal(null, player.Audio);
        await player.Send("set_property", "aid", 2);
        await Until(() => player.Audio == 2);
        await player.Send("set_property", "aid", 1);
        await Until(() => player.Audio == 1);
        await player.Send("quit");
        await play;
    })),
    ("player: a hung mpv is killed", () => WithMpv(async player =>
    {
        if (OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource();
        var play = player.Play(Test(60), stop.Token);
        await Until(() => player.Time > 0.1);
        Process.Start("kill", ["-STOP", $"{player.ProcessId}"]).WaitForExit();
        stop.Cancel();
        Equal(End.Failed, (await play).End);
    })),
    ("player: mpv that stops answering by itself is killed", () => WithMpv(async player =>
    {
        if (OperatingSystem.IsWindows()) return;
        var play = player.Play(Test(60));
        await Until(() => player.Time > 1.5); // alive through several checks
        Process.Start("kill", ["-STOP", $"{player.ProcessId}"]).WaitForExit();
        var result = await play;
        Equal((End.Failed, "mpv завис"), (result.End, result.Error));
    }, check: 0.4)),
    ("player: resume, control, tracks, end", () => WithMpv(async player =>
    {
        var ticks = 0;
        player.Progress += () => ticks++;
        var sub = Path.Combine(dir, "a.srt");
        File.WriteAllText(sub, "1\n00:00:00,000 --> 00:01:00,000\nhi\n");
        var play = player.Play(Test(60) with { Picture = Picture.Options(new State { SoftwareDecoding = true, Motion = Motion.Smooth }, Gpu.Other), Start = 20, Volume = 55, Sub = 2, Subs = [(sub, "rus"), (sub, "eng")] });
        await Until(() => player.Time > 20.2 && player.Sub == 2);
        await player.Send("osd-msg-bar", "seek", 15);
        await Until(() => player.Time > 35);
        Equal(true, ticks > 0);
        await player.Send("quit");
        var result = await play;
        Equal(End.Stopped, result.End);
        Equal(true, result.Time is > 35 and < 45);
        Equal(60.0, Math.Round(result.Duration));
        Equal((55.0, 2), (player.Volume, player.Sub));
    })),
    ("player: plays to the end", () => WithMpv(async player =>
        Equal(End.Finished, (await player.Play(Test(3))).End))),
    ("player: a stream that breaks off is a failure, not the end", () => WithMpv(async player =>
    {
        // Ten segments are promised, one exists.
        var list = Path.Combine(dir, "broken.m3u8");
        var make = Process.Start(new ProcessStartInfo("mpv", ["--no-config", "--really-quiet", "av://lavfi:testsrc=duration=4:size=64x64:rate=10",
            $"--o={Path.Combine(dir, "s0.ts")}", "--of=mpegts", "--ovc=mpeg2video"]))!;
        await make.WaitForExitAsync();
        File.WriteAllText(list, "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" + string.Concat(Enumerable.Range(0, 10).Select(i => $"#EXTINF:4,\ns{i}.ts\n")) + "#EXT-X-ENDLIST\n");
        var result = await player.Play(Test(1) with { Url = list });
        Equal((End.Failed, 40.0), (result.End, Math.Round(result.Duration)));
    })),
    ("player: cancelled before the start, it closes at once", () => WithMpv(async player =>
        Equal(End.Stopped, (await player.Play(Test(60), new CancellationToken(true))).End))),
    ("player: quitting early keeps the remembered subtitles", () => WithMpv(async player =>
    {
        var play = player.Play(Test(60) with { Sub = 5 });
        await Until(() => player.Time > 0.1);
        await player.Send("quit");
        await play;
        Equal(5, player.Sub);
    })),
    ("a locked state file does not throw", () =>
    {
        var path = Path.Combine(dir, "locked", "state.json");
        var s = State.Load(path);
        var errors = 0;
        s.SaveFailed += _ => errors++;
        Directory.CreateDirectory(path + ".tmp"); // the temporary file cannot be created
        s.Save();
        Equal(1, errors);
        return Task.CompletedTask;
    }),
    ("player: a bad link and a killed player are failures, not crashes", () => WithMpv(async player =>
    {
        Equal(End.Failed, (await player.Play(Test(1) with { Url = "/no/such/file" })).End);
        var play = player.Play(Test(60));
        await Until(() => player.Time > 0.2);
        Process.GetProcessById(player.ProcessId).Kill();
        Equal(End.Failed, (await play).End);
    })),
};
foreach (var (name, body) in tests)
{
    try
    {
        await body().WaitAsync(TimeSpan.FromSeconds(20));
        Console.WriteLine($"ok    {name}");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}\n      {e}");
    }
}
Directory.Delete(dir, true);
return failed;

static int Unsent(State state) => state.Positions.Values.Count(p => !p.Sent);

static PlayRequest Test(int seconds) =>
    new($"av://lavfi:testsrc=duration={seconds}:size=64x64:rate=10", "Тест", 0, null, 100, null, null, []);

static async Task WithMpv(Func<Player, Task> body, double check = 5)
{
    try { Process.Start(new ProcessStartInfo("mpv", "--version") { RedirectStandardOutput = true })!.WaitForExit(); }
    catch (System.ComponentModel.Win32Exception) { Console.WriteLine("      (skipped: no mpv in PATH)"); return; }
    var player = new Player("mpv") { CheckTime = TimeSpan.FromSeconds(check) };
    player.ExtraArgs.AddRange(["--vo=null", "--ao=null", "--force-window=no", "--really-quiet"]);
    await body(player);
}

static async Task Until(Func<bool> done)
{
    for (var i = 0; i < 100; i++)
    {
        if (done()) return;
        await Task.Delay(100);
    }
    throw new TimeoutException("condition never became true");
}

static void Equal<T>(T expected, T actual)
{
    if (!Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
}

static async Task Throws<T>(Func<Task> body) where T : Exception
{
    try { await body(); }
    catch (T) { return; }
    throw new Exception($"expected {typeof(T).Name}");
}
