using System.Runtime.InteropServices;

namespace WinPub;

/// <summary>Sets the refresh rate of the main screen to the frame rate of the film, and back.</summary>
public static class Display
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Mode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TrueType, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public short LogPixels;
        public int Bits, Width, Height, Flags, Frequency;
        public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsW(string? device, int index, ref Mode mode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsExW(string? device, ref Mode mode, nint window, int flags, nint more);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsExW(string? device, nint mode, nint window, int flags, nint more);

    static bool changed;

    /// <summary>The best rate for the film, or null when the current one is as good. Whole multiples only: 24 frames fit 120 Hz, not 60.</summary>
    public static int? Choose(double fps, int current, IEnumerable<int> available)
    {
        if (fps is < 10 or > 200) return null;
        var fitting = available.Where(r => Misfit(r) < 0.002).ToList();
        if (fitting.Count == 0) return null;
        // An exact match comes before 24.000 for 23.976; then the highest, which keeps the interface smooth.
        var best = fitting.OrderBy(r => Misfit(r) > 0.0005).ThenByDescending(r => r).First();
        return best == current ? null : best;

        double Misfit(int rate)
        {
            var times = Math.Round(Exact(rate) / fps);
            return times < 1 ? 1 : Math.Abs(Exact(rate) / fps / times - 1);
        }
    }

    /// <summary>Windows calls 23.976 Hz "23" and 119.88 Hz "119".</summary>
    static double Exact(int rate) => rate is 23 or 29 or 47 or 59 or 71 or 95 or 119 or 143 or 239 ? (rate + 1) / 1.001 : rate;

    /// <summary>Changes the rate and says to what, or null when nothing had to change.</summary>
    public static int? Match(double fps)
    {
        var size = (short)Marshal.SizeOf<Mode>();
        var now = new Mode { Size = size };
        if (!EnumDisplaySettingsW(null, -1, ref now)) return null;
        var modes = new List<Mode>();
        var mode = new Mode { Size = size };
        for (var i = 0; EnumDisplaySettingsW(null, i, ref mode); i++)
            if ((mode.Width, mode.Height, mode.Bits, mode.Flags) == (now.Width, now.Height, now.Bits, now.Flags)) modes.Add(mode);
        if (Choose(fps, now.Frequency, modes.Select(m => m.Frequency)) is not { } rate) return null;
        var chosen = modes.First(m => m.Frequency == rate);
        const int temporary = 4; // Windows itself puts the old mode back if the app dies
        if (ChangeDisplaySettingsExW(null, ref chosen, 0, temporary, 0) != 0) return null;
        changed = true;
        return rate;
    }

    public static void Restore()
    {
        if (!changed) return;
        changed = false;
        ChangeDisplaySettingsExW(null, 0, 0, 0, 0);
    }
}
