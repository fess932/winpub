using System.Security.Cryptography;
using System.Text.Json;

namespace WinPub;

/// <summary>Where a video was stopped on this computer. Sent: kino.pub has it too.</summary>
public record Position(int Id, int Season, int Video, int Time, int Duration, bool Watched, bool Sent = false, DateTime Saved = default);

public record Tracks(int? Audio, int? Sub);

public class State
{
    public string? Access { get; set; }
    public string? Refresh { get; set; }
    public int Requests { get; set; } = 1;
    /// <summary>Widest picture to play; 0 means the best available.</summary>
    public int MaxWidth { get; set; }

    /// <summary>Better scaling, no halos around edges, no steps in dark gradients. Costs some work for the video card.</summary>
    public bool BetterPicture { get; set; } = true;
    public bool SmoothSquares { get; set; } = true;

    /// <summary>Decodes on the processor: slower, but free of the video driver's bugs.</summary>
    public bool SoftwareDecoding { get; set; }

    /// <summary>The film gets the whole screen from Windows instead of a window over it.</summary>
    public bool ExclusiveScreen { get; set; } = true;

    /// <summary>RTX or Intel Video Super Resolution for videos up to 1080p.</summary>
    public bool GpuUpscale { get; set; } = true;

    /// <summary>Sets the refresh rate of the screen to the frame rate of the film.</summary>
    public bool MatchRate { get; set; }

    public Motion Motion { get; set; }
    public bool Fullscreen { get; set; }
    public double Volume { get; set; } = 100;
    public Dictionary<string, Position> Positions { get; set; } = [];
    public Dictionary<string, Tracks> Tracks { get; set; } = [];
    public List<string> Searches { get; set; } = [];

    /// <summary>When 4K, HEVC and HDR were last seen on for this device.</summary>
    public DateTime DeviceChecked { get; set; }

    string path = "";

    /// <summary>Where the app keeps its data.</summary>
    public string Folder => Path.GetDirectoryName(path)!;

    public static string Key(int id, int season, int video) => $"{id}/{season}/{video}";

    public static State Load(string path)
    {
        State? state = null;
        if (File.Exists(path))
        {
            try
            {
                state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            }
            catch (JsonException)
            {
                File.Move(path, path + ".bad", true);
            }
        }
        state ??= new State();
        state.path = path;
        state.Access = Unprotect(state.Access);
        state.Refresh = Unprotect(state.Refresh);
        return state;
    }

    /// <summary>Called when the file could not be written. The data stays in memory for the next save.</summary>
    public event Action<Exception>? SaveFailed;

    /// <summary>Writes to a temporary file first, so that neither a crash nor a power cut leaves half a file.</summary>
    public void Save()
    {
        lock (this)
        {
            var copy = (State)MemberwiseClone();
            copy.Access = Protect(Access);
            copy.Refresh = Protect(Refresh);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var file = File.Create(path + ".tmp"))
                {
                    JsonSerializer.Serialize(file, copy);
                    file.Flush(true);
                }
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SaveFailed?.Invoke(e); // an antivirus may hold the file; that must not stop a film
            }
        }
    }

    public void AddSearch(string query)
    {
        Searches.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        Searches.Insert(0, query);
        if (Searches.Count > 8) Searches.RemoveRange(8, Searches.Count - 8);
        Save();
    }

#if WINDOWS
    static string? Protect(string? s) => s == null ? null
        : Convert.ToBase64String(ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));

    static string? Unprotect(string? s)
    {
        if (s == null) return null;
        try
        {
            return System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null; // another Windows user or machine: activate again
        }
    }
#else
    static string? Protect(string? s) => s;
    static string? Unprotect(string? s) => s;
#endif
}
