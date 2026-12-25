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
    ("lists: pages, mixed types, cache", async () =>
    {
        using var server = new FakeServer();
        var (api, _) = server.Client(dir);
        var (cards, more) = await api.GetCards("items/fresh?type=movie", 1, default);
        Equal(new Card(7, "Кот & пёс", "2024 · 4K", "p.jpg"), cards.Single());
        Equal(true, more);
        await api.GetCards("items/fresh?type=movie", 1, default);
        Equal(1, server.Calls("items/fresh"));
        Equal(false, (await api.GetCards("items/fresh?type=movie", 2, default)).More);
        Equal(2, (await api.GetWatching(default)).Count);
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
        Equal(2, state.Positions.Count);
        server.Broken = false;
        await api.SendPositions();
        Equal(0, state.Positions.Count);
        Equal(1, server.Calls("watching/toggle?id=5&video=3&season=1&status=1"));
    }),
    ("a block page does not delete positions, and a late retry does not win", async () =>
    {
        using var server = new FakeServer { Forbidden = 1 };
        var (api, state) = server.Client(dir);
        state.Positions["x"] = new(5, 1, 3, 100, 1000, false);
        await api.SendPositions();
        Equal(1, state.Positions.Count);
        server.Broken = true;
        var old = api.SendPositions();
        state.Positions["x"] = new(5, 1, 3, 950, 1000, false);
        var last = api.SendPositions();
        server.Broken = false;
        await Task.WhenAll(old, last);
        Equal(true, server.Log.Last(c => c.Contains("marktime")).EndsWith("time=950"));
        Equal(0, state.Positions.Count);
    }),
    ("player: going back to the first audio track is remembered", () => WithMpv(async player =>
    {
        var play = player.Play(Test(60) with { Url = "av://lavfi:testsrc=duration=60:size=64x64:rate=10[out0];sine=duration=60[out1];sine=duration=60[out2]" });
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
    ("player: resume, control, tracks, end", () => WithMpv(async player =>
    {
        var ticks = 0;
        player.Progress += () => ticks++;
        var sub = Path.Combine(dir, "a.srt");
        File.WriteAllText(sub, "1\n00:00:00,000 --> 00:01:00,000\nhi\n");
        var play = player.Play(Test(60) with { Start = 20, Volume = 55, Sub = 2, Subs = [(sub, "rus"), (sub, "eng")] });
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

static PlayRequest Test(int seconds) =>
    new($"av://lavfi:testsrc=duration={seconds}:size=64x64:rate=10", "Тест", 0, null, 100, null, null, []);

static async Task WithMpv(Func<Player, Task> body)
{
    try { Process.Start(new ProcessStartInfo("mpv", "--version") { RedirectStandardOutput = true })!.WaitForExit(); }
    catch (System.ComponentModel.Win32Exception) { Console.WriteLine("      (skipped: no mpv in PATH)"); return; }
    var player = new Player("mpv");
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
