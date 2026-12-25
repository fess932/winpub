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
    async Task Watch(Item item, Video video, double start)
    {
        if (player != null) return;
        var page = pages.Peek();
        player = new Player(MpvPath, App.DataFile("mpv.log"));
        stop = new();
        var ct = stop.Token;
        var current = video;
        Toast("Открываю…");
        player.Progress += () => SavePosition(current);
        try
        {
            var retries = 0;
            while (true)
            {
                // Links expire, so an old page asks for new ones.
                if (retries > 0 || DateTime.UtcNow - item.Loaded > TimeSpan.FromMinutes(30))
                {
                    item = await api.GetItem(item.Id, ct);
                    current = item.Videos.First(v => (v.Season, v.Number) == (current.Season, current.Number));
                }
                sent = DateTime.UtcNow;
                var (url, subs) = Api.PickStream(current, state.MaxWidth);
                var tracks = state.Tracks.GetValueOrDefault($"{item.Id}");
                var title = item.Videos.Count > 1 ? $"{item.Title} · {EpisodeName(current)} {current.Title}" : item.Title;
                var bandwidth = await api.GetBandwidth(url, state.MaxWidth, ct);
                ct.ThrowIfCancellationRequested();
                playing = (item, current);
                skip = 0;
                var result = await player.Play(new(url, title, start, bandwidth, state.Volume, tracks?.Audio, tracks?.Sub, subs), ct);

                state.Volume = player.Volume;
                if (result.Duration > 0) state.Tracks[$"{item.Id}"] = new(player.Audio, player.Sub);
                SavePosition(current);
                SendPositions();
                // The list keeps up, so that going back to this episode continues where it stopped.
                var index = item.Videos.IndexOf(current);
                if (result.Duration > 0) item.Videos[index] = current = current with { Time = (int)result.Time, Duration = (int)result.Duration };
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
            if (closing) Close();
            else
            {
                Activate();
                if (IsOpen(page)) Replace(ItemPage(item.Id));
            }
        }
    }

    /// <summary>Saves the position on disk at once, and on kino.pub about once a minute and at the end.</summary>
    void SavePosition(Video video)
    {
        if (player is not { Duration: > 0 } p) return;
        state.Positions[State.Key(video.Id, video.Season, video.Number)] =
            new(video.Id, video.Season, video.Number, (int)p.Time, (int)p.Duration, Video.Finished(p.Time, p.Duration));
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
        void On(Pad button, params object[] command)
        {
            if (pressed.HasFlag(button)) _ = player!.Send(command);
        }
        On(Pad.A, "osd-auto", "cycle", "pause");
        On(Pad.X, "osd-msg", "cycle", "audio");
        On(Pad.Y, "osd-msg", "cycle", "sub");
        On(Pad.Left, "osd-msg-bar", "seek", -10);
        On(Pad.Right, "osd-msg-bar", "seek", 10);
        On(Pad.LB, "osd-msg-bar", "seek", -60);
        On(Pad.RB, "osd-msg-bar", "seek", 60);
        On(Pad.Up, "osd-msg-bar", "add", "volume", 5);
        On(Pad.Down, "osd-msg-bar", "add", "volume", -5);
        On(Pad.Start, "show-progress");
        if (pressed.HasFlag(Pad.B)) stop.Cancel();
        if (pressed.HasFlag(Pad.LT)) Skip(-1);
        if (pressed.HasFlag(Pad.RT)) Skip(1);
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
