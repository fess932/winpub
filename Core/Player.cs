using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinPub;

public record PlayRequest(string Url, string Title, double Start, long? Bandwidth, double Volume,
    int? Audio, int? Sub, List<(string Url, string Lang)> Subs);

public enum End { Stopped, Finished, Failed }

public record PlayResult(End End, double Time, double Duration, string? Error);

/// <summary>Runs mpv in its own process, so a player crash cannot take the app down.</summary>
public class Player(string mpv, string? logFile = null)
{
    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    const int SubtitleAdded = 1;

    readonly SemaphoreSlim writing = new(1);
    NamedPipeClientStream? pipe;
    double lastTick;

    public int ProcessId { get; private set; }
    public double Time { get; private set; }
    public double Duration { get; private set; }
    public double Volume { get; private set; }
    public int? Audio { get; private set; }
    public int? Sub { get; private set; }

    /// <summary>Extra mpv options; the tests use it to play without a window.</summary>
    public List<string> ExtraArgs { get; } = [];

    /// <summary>Raised about every 10 seconds of video, and after a seek.</summary>
    public event Action? Progress;

    public async Task<PlayResult> Play(PlayRequest request)
    {
        (Time, Duration, Volume, Audio, Sub, lastTick) = (request.Start, 0, request.Volume, request.Audio, request.Sub, request.Start);
        var name = $"winpub-{Guid.NewGuid():N}";
        var address = OperatingSystem.IsWindows() ? $@"\\.\pipe\{name}" : $"/tmp/{name}";
        var info = new ProcessStartInfo(mpv) { UseShellExecute = false };
        string[] args =
        [
            "--no-config", "--fs", "--force-window=immediate", $"--input-ipc-server={address}",
            // HDR10 goes to the display as is when Windows is in HDR mode, and is tone mapped when it is not.
            "--vo=gpu-next", "--target-colorspace-hint=auto", "--target-colorspace-hint-mode=source",
            "--hwdec=auto-safe",
            "--cache=yes", "--demuxer-max-bytes=600MiB", "--demuxer-max-back-bytes=200MiB",
            "--network-timeout=30", "--demuxer-lavf-o=seg_max_retry=5",
            $"--hls-bitrate={request.Bandwidth?.ToString() ?? "max"}",
            FormattableString.Invariant($"--start={request.Start:0}"), FormattableString.Invariant($"--volume={request.Volume:0}"),
            $"--aid={request.Audio?.ToString() ?? "auto"}", $"--force-media-title={request.Title}",
            "--osd-playing-msg=${media-title}", "--osd-font-size=32",
            .. logFile == null ? Array.Empty<string>() : [$"--log-file={logFile}"],
            .. ExtraArgs, "--", request.Url,
        ];
        foreach (var arg in args) info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new IOException("mpv не запустился");
        ProcessId = process.Id;
        End? end = null;
        string? error = null;
        try
        {
            using var connection = new NamedPipeClientStream(".", OperatingSystem.IsWindows() ? name : address, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Connect(connection, process);
            pipe = connection;
            string[] observed = ["time-pos", "duration", "volume", "aid", "sid"];
            for (var i = 0; i < observed.Length; i++) await Send("observe_property", i + 1, observed[i]);

            using var reader = new StreamReader(connection, Encoding.UTF8, leaveOpen: true);
            var ready = false;
            var subs = new Queue<(string Url, string Lang)>(request.Subs);
            while (await ReadLine(reader) is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject message) continue;
                if ((int?)message["request_id"] == SubtitleAdded) await AddSubtitle();
                switch ((string?)message["event"])
                {
                    case "file-loaded":
                        ready = true;
                        await AddSubtitle();
                        break;
                    case "property-change":
                        OnProperty((string?)message["name"], message["data"] as JsonValue, ready);
                        break;
                    case "end-file":
                        end = (string?)message["reason"] switch { "eof" => End.Finished, "error" => End.Failed, _ => End.Stopped };
                        error = (string?)message["file_error"];
                        break;
                }
            }

            // After the picture is up, so that subtitles do not delay the start. One by one, so that
            // their numbers are the same every time and the remembered choice stays right.
            async Task AddSubtitle()
            {
                if (subs.TryDequeue(out var sub)) await Write(SubtitleAdded, "sub-add", sub.Url, "auto", sub.Lang, sub.Lang);
                else if (request.Sub is { } chosen) await Send("set_property", "sid", chosen);
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException)
        {
            error = e.Message;
        }
        finally
        {
            pipe = null;
        }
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

    static async Task<string?> ReadLine(StreamReader reader)
    {
        try { return await reader.ReadLineAsync(); }
        catch (IOException) { return null; } // mpv is gone
    }

    void OnProperty(string? name, JsonValue? data, bool ready)
    {
        double? number = data?.GetValueKind() == JsonValueKind.Number ? data.GetValue<double>() : null;
        switch (name)
        {
            case "time-pos" when number is { } time:
                Time = time;
                if (Math.Abs(time - lastTick) < 10) break;
                lastTick = time;
                Progress?.Invoke();
                break;
            case "duration" when number is { } duration: Duration = duration; break;
            case "volume" when number is { } volume: Volume = volume; break;
            case "aid" when ready && number is { } audio: Audio = (int)audio; break;
            case "sid" when ready: Sub = (int?)number; break;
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
