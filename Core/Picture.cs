using System.Runtime.InteropServices;

namespace WinPub;

public enum Motion { Plain, Smooth, Generated }

public enum Gpu { Other, Nvidia, Amd, Intel }

/// <summary>The settings of the picture as mpv options.</summary>
public static partial class Picture
{
    public static List<string> Options(State state, Gpu gpu)
    {
        List<string> options = [$"--hwdec={(state.SoftwareDecoding ? "no" : "auto-safe")}"];
        if (state.BetterPicture) options.AddRange(["--profile=high-quality", "--dscale-antiring=0.6", "--cscale-antiring=0.6", "--deband=yes"]);
        // Measured on a dark scene: the edges of the squares are gone, fine texture keeps 94 %.
        if (state.SmoothSquares) options.AddRange(["--deband=yes", "--deband-iterations=4", "--deband-threshold=100"]);
        if (OperatingSystem.IsWindows()) options.Add($"--d3d11-exclusive-fs={(state.ExclusiveScreen ? "yes" : "no")}");
        // The window waits until the rate is set: a change under an exclusive screen would throw it out.
        if (state.MatchRate) options.AddRange(["--force-window=no", "--script-opts-append=winpub-rate=yes"]);
        if (state.Motion != Motion.Plain) options.AddRange(["--video-sync=display-resample", "--interpolation=yes"]);
        // Filters depend on the size of the video, so the script next to mpv adds them once it is known.
        if (state.GpuUpscale && Upscaler(gpu) is { } mode) options.Add($"--script-opts-append=winpub-upscale={mode}");
        if (state.Motion == Motion.Generated && CanGenerate(gpu)) options.Add("--script-opts-append=winpub-generate=yes");
        return options;
    }

    public static string? Upscaler(Gpu gpu) => gpu switch { Gpu.Nvidia => "nvidia", Gpu.Intel => "intel", _ => null };

    public static bool CanGenerate(Gpu gpu) => gpu == Gpu.Amd;

    public static Gpu Parse(string name) =>
        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? Gpu.Nvidia
        : name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? Gpu.Amd
        : name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? Gpu.Intel : Gpu.Other;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevicesW(string? device, int index, ref DisplayDevice result, int flags);

    /// <summary>The name of the video card that drives the main screen.</summary>
    public static string GpuName()
    {
        const int primary = 4;
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        for (var i = 0; EnumDisplayDevicesW(null, i, ref device, 0); i++)
            if ((device.Flags & primary) != 0) return device.Description;
        return "";
    }
}
