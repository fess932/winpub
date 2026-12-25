using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinPub;

public record PlayRequest(string Url, string Title, double Start, long? Bandwidth, double Volume,
    int? Audio, int? Sub, List<(string Url, string Lang)> Subs, About? About = null, List<string>? Picture = null);

/// <summary>What the player shows about the film.</summary>
public record About(string Subtitle, string Info, string Plot, bool Gamepad);

public enum End { Stopped, Finished, Failed }

public record PlayResult(End End, double Time, double Duration, string? Error);

/// <summary>Runs mpv in its own process, so a player crash cannot take the app down.</summary>
public class Player(string mpv, string? logFile = null)
{
    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    const int SubtitleAdded = 1, SubtitleChosen = 2;

    readonly SemaphoreSlim writing = new(1);
    NamedPipeClientStream? pipe;
    double lastTick;
    bool subShown;
    bool audioKnown;

    /// <summary>mpv is asked this often whether it is alive; after three questions without an answer it is killed.</summary>
    public TimeSpan CheckTime { get; init; } = TimeSpan.FromSeconds(5);

    public int ProcessId { get; private set; }
    public double Time { get; private set; }
    public double Duration { get; private set; }
    public double Volume { get; private set; }
    public int? Audio { get; private set; }
    public int? Sub { get; private set; }

    /// <summary>A menu of the player is open and takes the keys.</summary>
    public bool MenuOpen { get; private set; }

    /// <summary>Extra mpv options; the tests use it to play without a window.</summary>
    public List<string> ExtraArgs { get; } = [];

    /// <summary>Raised about every 15 seconds of video, and after a seek.</summary>
    public event Action? Progress;

    /// <summary>Gets the screen ready for this many frames a second; the picture waits for it.</summary>
    public Action<double>? PrepareScreen { get; set; }

    async Task Prepare(double fps)
    {
        try { await Task.Run(() => PrepareScreen?.Invoke(fps)); }
        finally { await Send("script-message", "winpub-ready"); }
    }

    /// <summary>The previous (-1) or the next (1) video was asked for in the player.</summary>
    public event Action<int>? Skip;

    /// <summary>Our own interface, when it lies next to mpv; otherwise mpv shows its own.</summary>
    string[] Interface(About? about)
    {
        var script = Path.Combine(Path.GetDirectoryName(mpv) ?? "", "winpub.lua");
        if (!File.Exists(script)) return [];
        return
        [
            "--osc=no", "--osd-bar=no", $"--script={script}",
            $"--script-opts-append=winpub-subtitle={about?.Subtitle}", $"--script-opts-append=winpub-info={about?.Info}",
            $"--script-opts-append=winpub-plot={about?.Plot.ReplaceLineEndings(" ")}", $"--script-opts-append=winpub-pad={(about?.Gamepad == true ? "yes" : "no")}",
        ];
    }

    public async Task<PlayResult> Play(PlayRequest request, CancellationToken stop = default)
    {
        (Time, Duration, Volume, Audio, Sub, lastTick) = (request.Start, 0, request.Volume, request.Audio, request.Sub, request.Start);
        (subShown, audioKnown, MenuOpen) = (false, false, false);
        var name = $"winpub-{Guid.NewGuid():N}";
        var address = OperatingSystem.IsWindows() ? $@"\\.\pipe\{name}" : $"/tmp/{name}";
        var info = new ProcessStartInfo(mpv) { UseShellExecute = false };
        string[] args =
        [
            "--no-config", "--fs", "--force-window=immediate", $"--input-ipc-server={address}",
            // HDR10 goes to the display as is when Windows is in HDR mode, and is tone mapped when it is not.
            "--vo=gpu-next", "--target-colorspace-hint=auto", "--target-colorspace-hint-mode=source",
            .. request.Picture ?? [],
            "--cache=yes", "--demuxer-max-bytes=600MiB", "--demuxer-max-back-bytes=200MiB",
            "--network-timeout=30", "--demuxer-lavf-o=seg_max_retry=5",
            $"--hls-bitrate={request.Bandwidth?.ToString() ?? "max"}",
            FormattableString.Invariant($"--start={request.Start:0}"), FormattableString.Invariant($"--volume={request.Volume:0}"),
            $"--aid={request.Audio?.ToString() ?? "auto"}", $"--force-media-title={request.Title}",
            .. Interface(request.About),
            .. logFile == null ? Array.Empty<string>() : [$"--log-file={logFile}"],
            .. ExtraArgs, "--", request.Url,
        ];
        foreach (var arg in args) info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new IOException("mpv не запустился");
        ProcessId = process.Id;
        End? end = null;
        string? error = null;
        var unanswered = 0;
        using var over = new CancellationTokenSource();
        try
        {
            using var connection = new NamedPipeClientStream(".", OperatingSystem.IsWindows() ? name : address, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Connect(connection, process);
            pipe = connection;
            using var stopping = stop.Register(() => _ = Quit(process)); // runs at once if already cancelled
            string[] observed = ["time-pos", "duration", "volume", "aid", "sid", "user-data/winpub/menu"];
            for (var i = 0; i < observed.Length; i++) await Send("observe_property", i + 1, observed[i]);

            _ = Watch();
            var subsReady = false;
            var subs = new Queue<(string Url, string Lang)>(request.Subs);
            await foreach (var line in ReadLines(connection))
            {
                unanswered = 0;
                if (JsonNode.Parse(line) is not JsonObject message) continue;
                if ((int?)message["request_id"] == SubtitleAdded) await AddSubtitle();
                if ((int?)message["request_id"] == SubtitleChosen) subsReady = true;
                switch ((string?)message["event"])
                {
                    case "file-loaded":
                        await AddSubtitle();
                        break;
                    case "property-change":
                        OnProperty((string?)message["name"], message["data"] as JsonValue, subsReady);
                        break;
                    case "client-message" when message["args"] is JsonArray { Count: 2 } a && (string?)a[0] == "winpub-skip":
                        Skip?.Invoke((string?)a[1] == "-1" ? -1 : 1);
                        break;
                    case "client-message" when message["args"] is JsonArray { Count: 2 } a && (string?)a[0] == "winpub-rate":
                        _ = Prepare(Api.Num(a[1]));
                        break;
                    case "end-file":
                        end = (string?)message["reason"] switch { "eof" => End.Finished, "error" => End.Failed, _ => End.Stopped };
                        error = (string?)message["file_error"];
                        break;
                }
            }

            // A video driver can hang mpv for good. Counting questions and not time lets the computer sleep meanwhile.
            async Task Watch()
            {
                using var timer = new PeriodicTimer(CheckTime);
                while (!over.IsCancellationRequested && await timer.WaitForNextTickAsync(CancellationToken.None))
                {
                    if (over.IsCancellationRequested) return;
                    if (unanswered++ < 3) _ = Send("get_property", "pid");
                    else
                    {
                        error = "mpv завис";
                        process.Kill();
                        return;
                    }
                }
            }

            // After the picture is up, so that subtitles do not delay the start. One by one, so that
            // their numbers are the same every time and the remembered choice stays right.
            async Task AddSubtitle()
            {
                if (subs.TryDequeue(out var sub)) await Write(SubtitleAdded, "sub-add", sub.Url, "auto", sub.Lang, sub.Lang);
                else if (request.Sub is { } chosen) await Write(SubtitleChosen, "set_property", "sid", chosen);
                else subsReady = true;
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException)
        {
            error ??= $"канал mpv: {e.Message} ({e.HResult:X})";
        }
        finally
        {
            pipe = null;
            over.Cancel();
        }
        // ffmpeg skips what it cannot download, so a lost connection looks like the end of the film.
        if (end == End.Finished && Duration > 0 && !Video.Finished(Time, Duration)) (end, error) = (End.Failed, "поток оборвался");
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(patience.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
        }
        // No end-file event means that mpv crashed or was closed before it could say so.
        end ??= process.HasExited && process.ExitCode == 0 ? End.Stopped : End.Failed;
        return new(end.Value, Time, Duration, error);
    }

    /// <summary>On Windows mpv sometimes writes zero bytes. That is not the end of the pipe, but StreamReader thinks so.</summary>
    static async IAsyncEnumerable<string> ReadLines(PipeStream pipe)
    {
        var chunk = new byte[16384];
        var line = new MemoryStream();
        while (true)
        {
            var count = await pipe.ReadAsync(chunk);
            if (count == 0 && !(OperatingSystem.IsWindows() && pipe.IsConnected)) yield break;
            for (var i = 0; i < count; i++)
            {
                if (chunk[i] != '\n')
                {
                    line.WriteByte(chunk[i]);
                    continue;
                }
                yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                line.SetLength(0);
            }
        }
    }

    /// <summary>Asks mpv to close, and makes it if it hangs: otherwise the app could not be closed either.</summary>
    async Task Quit(Process process)
    {
        _ = Send("quit");
        await Task.Delay(5000);
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException)
        {
            // it closed in time and is already disposed
        }
    }

    static async Task Connect(NamedPipeClientStream connection, Process process)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                await connection.ConnectAsync(100);
                return;
            }
            catch (Exception e) when (e is TimeoutException or IOException or System.Net.Sockets.SocketException)
            {
                if (process.HasExited) throw new IOException($"mpv закрылся с кодом {process.ExitCode}");
                if (i >= 150)
                {
                    process.Kill();
                    throw new IOException("mpv не отвечает");
                }
                await Task.Delay(50);
            }
        }
    }

    void OnProperty(string? name, JsonValue? data, bool subsReady)
    {
        double? number = data?.GetValueKind() == JsonValueKind.Number ? data.GetValue<double>() : null;
        switch (name)
        {
            case "time-pos" when number is { } time:
                Time = time;
                if (Math.Abs(time - lastTick) < 15) break;
                lastTick = time;
                Progress?.Invoke();
                break;
            case "user-data/winpub/menu": MenuOpen = data?.GetValueKind() == JsonValueKind.True; break;
            case "duration" when number is { } duration: Duration = duration; break;
            case "volume" when number is { } volume: Volume = volume; break;
            // Only a changed track is a choice; the first number is what mpv picked itself.
            case "aid" when number is { } audio:
                if (audioKnown) Audio = (int)audio;
                audioKnown = true;
                break;
            // "Off" counts only after subtitles were on: an episode may simply lack the remembered ones.
            case "sid" when subsReady && (number != null || subShown): (Sub, subShown) = ((int?)number, true); break;
        }
    }

    /// <summary>Sends a command to mpv. Does nothing when no video is playing.</summary>
    public Task Send(params object[] command) => Write(0, command);

    async Task Write(int id, params object[] command)
    {
        await writing.WaitAsync();
        try
        {
            if (pipe is { } p)
                await p.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { command, async = true, request_id = id }, Json) + "\n"));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // mpv closed between the check and the write; Play() reports how it ended
        }
        finally
        {
            writing.Release();
        }
    }
}
