using System.Text.RegularExpressions;

namespace WinPub;

public static partial class Hls
{
    [GeneratedRegex(@"[:,]BANDWIDTH=(\d+)")] private static partial Regex Bandwidth();
    [GeneratedRegex(@"RESOLUTION=(\d+)x")] private static partial Regex Width();

    /// <summary>Bandwidth of the widest variant within the limit; among equals, the highest one.</summary>
    public static long? PickBandwidth(string master, int maxWidth)
    {
        var variants = master.Split('\n')
            .Where(l => l.StartsWith("#EXT-X-STREAM-INF:") && Bandwidth().IsMatch(l) && Width().IsMatch(l))
            .Select(l => (Width: int.Parse(Width().Match(l).Groups[1].Value), Rate: long.Parse(Bandwidth().Match(l).Groups[1].Value)))
            .ToList();
        var fitting = variants.Where(v => maxWidth == 0 || v.Width <= maxWidth).ToList();
        if (fitting.Count > 0) return fitting.Max().Rate;
        return variants.Count > 0 ? variants.Min().Rate : null;
    }
}
