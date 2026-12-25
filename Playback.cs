namespace WinPub;

public partial class MainWindow
{
    /// <summary>Not null while a film is on.</summary>
    Player? player;
    CancellationTokenSource stop = new();
    (Item Item, Video Video)? playing;
    int skip;
    bool closing;
    DateTime sent;

    static string MpvPath => Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe") is var bundled && File.Exists(bundled) ? bundled : "mpv";

    /// <summary>Plays a video and then the ones after it, until the user stops.</summary>
    async Task Watch(Task<Item> update, Video video, bool restart = false)
    {
        if (player != null) return;
        var page = pages.Peek();
        player = new Player(MpvPath, App.DataFile("mpv.log"));
        stop = new();
        var ct = stop.Token;
        var current = video;
        Item? item = null;
        Toast("Открываю…");
#if UITEST
        player.ExtraArgs.AddRange((Environment.GetEnvironmentVariable("WINPUB_MPV") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
#endif
        player.Progress += () => SavePosition(current);
        player.Skip += Skip;
        player.PrepareScreen = fps =>
        {
            if (Display.Match(fps) is { } rate) App.Log($"screen: {rate} Hz for {fps:0.###} frames a second");
        };
        try
        {
            // The page may show a stored position; the film must start from the real one.
            item = await update.WaitAsync(ct);
            current = item.Videos.FirstOrDefault(v => (v.Season, v.Number) == (video.Season, video.Number)) ?? throw new ApiException("Этого видео больше нет");
            double start = restart ? 0 : current.Resume;
            var retries = 0;
            while (true)
            {
                // Links expire, so stored ones are not good enough.
                if (retries > 0 || DateTime.UtcNow - item.Loaded > TimeSpan.FromMinutes(30))
                {
                    var linked = await api.Relink(current, ct);
                    item.Videos[item.Videos.IndexOf(current)] = current = linked;
                }
                sent = DateTime.UtcNow;
                var (url, subs) = Api.PickStream(current, state.MaxWidth);
                var tracks = state.Tracks.GetValueOrDefault($"{item.Id}");
                var subtitle = item.Videos.Count > 1 ? $"{EpisodeName(current)} · {current.Title}" : "";
                var bandwidth = await api.GetBandwidth(url, state.MaxWidth, ct);
                ct.ThrowIfCancellationRequested();
                playing = (item, current);
                skip = 0;
                var result = await player.Play(new(url, item.Title, start, bandwidth, state.Volume, tracks?.Audio, tracks?.Sub, subs, new(subtitle, item.Info, item.Plot, gamepad.Connected),
                    Picture.Options(state, Picture.Parse(Picture.GpuName()))), ct);

                state.Volume = player.Volume;
                if (result.Duration > 0) state.Tracks[$"{item.Id}"] = new(player.Audio, player.Sub);
                SavePosition(current);
                SendPositions();
                // The list keeps up, so that going back to this episode continues where it stopped.
                var index = item.Videos.IndexOf(current);
                if (result.Duration > 0) item.Videos[index] = current = current with
                {
                    Time = (int)result.Time, Status = Video.Finished(result.Time, result.Duration) ? 1 : 0,
                    Duration = current.Duration > 0 ? current.Duration : (int)result.Duration,
                };
                if (result.End == End.Failed)
                {
                    App.Log($"mpv: {result.Error}");
                    ct.ThrowIfCancellationRequested();
                    // A film that was already playing continues from the same second.
                    if (result.Time > start + 60) retries = 0;
                    if (result.Duration == 0 || retries++ >= 3) throw new ApiException($"Не удалось показать видео: {result.Error ?? "mpv закрылся"}");
                    start = result.Time;
                    continue;
                }
                var step = result.End == End.Finished ? 1 : skip;
                var next = step == 0 ? null : item.Videos.ElementAtOrDefault(index + step);
                if (next == null || ct.IsCancellationRequested) break;
                current = next;
                start = next.Resume;
                retries = 0;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ApiException("Не найден mpv.exe. Он должен лежать в папке mpv рядом с WinPub.exe.");
        }
        finally
        {
            player = null;
            playing = null;
            Display.Restore();
            if (closing) Close();
            else
            {
                Activate();
                if (IsOpen(page)) Replace(ItemPage(video.Id, item));
            }
        }
    }

    /// <summary>Saves the position on disk at once, and on kino.pub about once a minute and at the end.</summary>
    void SavePosition(Video video)
    {
        if (player is not { Duration: > 0 } p) return;
        state.Positions[State.Key(video.Id, video.Season, video.Number)] =
            new(video.Id, video.Season, video.Number, (int)p.Time, (int)p.Duration, Video.Finished(p.Time, p.Duration), Saved: DateTime.UtcNow);
        state.Save();
        if (DateTime.UtcNow - sent < TimeSpan.FromMinutes(1)) return;
        sent = DateTime.UtcNow;
        SendPositions();
    }

    /// <summary>Failing is fine here: the positions are on disk and go out next time.</summary>
    async void SendPositions()
    {
        try { await api.SendPositions(); }
        catch (Exception e) { App.Log($"positions: {e.Message}"); }
    }

    void ControlPlayer(Pad pressed)
    {
        (Pad Button, string Key)[] keys =
        [
            (Pad.A, "ENTER"), (Pad.Start, "TAB"), (Pad.LB, "Shift+LEFT"), (Pad.RB, "Shift+RIGHT"),
            (Pad.Left, "LEFT"), (Pad.Right, "RIGHT"), (Pad.Up, "UP"), (Pad.Down, "DOWN"),
        ];
        foreach (var (button, key) in keys)
            if (pressed.HasFlag(button)) _ = player!.Send("keypress", key);
        foreach (var (button, key) in TrackKeys)
            if (pressed.HasFlag(button)) _ = player!.Send("keydown", key);
        if (pressed.HasFlag(Pad.B))
        {
            if (player!.MenuOpen) _ = player.Send("keypress", "ESC");
            else stop.Cancel();
        }
        if (pressed.HasFlag(Pad.LT)) Skip(-1);
        if (pressed.HasFlag(Pad.RT)) Skip(1);
    }

    /// <summary>These act differently when held, so the player gets to know when they are let go.</summary>
    static readonly (Pad Button, string Key)[] TrackKeys = [(Pad.X, "a"), (Pad.Y, "s")];

    void ReleasePlayer(Pad released)
    {
        foreach (var (button, key) in TrackKeys)
            if (released.HasFlag(button)) _ = player?.Send("keyup", key);
    }

    void Skip(int step)
    {
        if (playing is not { } p || player is not { Duration: > 0 } || p.Item.Videos.ElementAtOrDefault(p.Item.Videos.IndexOf(p.Video) + step) == null) return;
        skip = step;
        _ = player.Send("quit");
    }

    /// <summary>Closing the window stops the film first, so that its position is saved.</summary>
    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (player == null) return;
        e.Cancel = true;
        closing = true;
        stop.Cancel();
    }
}
